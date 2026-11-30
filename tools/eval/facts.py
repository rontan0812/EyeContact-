#!/usr/bin/env python3
"""
事実シートを成果物(このリポジトリ)から自動で書き出す(採点表 第1版の F の評価者が読む)。
人の手で事実を書き足さない。どの版にも同じ決まりで書き出す。
使い方: python3 tools/eval/facts.py <リポジトリ> > facts.md
"""
import glob
import os
import re
import sys
import xml.etree.ElementTree as ET

ROOT = sys.argv[1] if len(sys.argv) > 1 else "."
APP = os.path.join(ROOT, "EyeContact")


def rel(p):
    return os.path.relpath(p, ROOT).replace("\\", "/")


def read(p):
    with open(p, encoding="utf-8-sig") as f:
        return f.read()


def files(pattern):
    return sorted(glob.glob(os.path.join(ROOT, pattern), recursive=True))


def grep(pattern, globs, ctx=0, limit=12, flags=0):
    """正規表現に合う行(ファイル:行: 文)。多すぎるときは limit まで。"""
    out = []
    rx = re.compile(pattern, flags)
    for g in globs:
        for p in files(g):
            lines = read(p).split("\n")
            for i, line in enumerate(lines):
                if rx.search(line):
                    lo, hi = max(0, i - ctx), min(len(lines), i + ctx + 1)
                    snippet = " / ".join(l.strip() for l in lines[lo:hi] if l.strip())
                    out.append(f"{rel(p)}:{i + 1}: {snippet[:260]}")
    more = len(out) - limit
    out = out[:limit]
    if more > 0:
        out.append(f"(ほか {more} 件)")
    return out


def section(title, lines):
    print(f"\n### {title}\n")
    if not lines:
        print("- (見つからない)")
    for l in lines:
        print(f"- {l}")


CS = ["EyeContact/**/*.cs"]
XAML = ["EyeContact/**/*.xaml"]
ALL = CS + XAML
DOCS = ["docs/**/*.md", "docs/**/*.html", "README.md"]

# ---------------------------------------------------------------- 画面の一覧と主ボタン
def build_methods():
    """Pages の各 Build* / Show* メソッドと、その中の主ボタン(Ui.Primary)の数。"""
    res = []
    for p in files("EyeContact/Pages/*.cs"):
        src = read(p)
        for m in re.finditer(r"\n\s*(?:private|public)\s+[\w<>?]+\s+((?:Build|Show)\w*)\s*\(", src):
            name = m.group(1)
            # 次のメソッドの始まりまでを本体とみなす
            nxt = re.search(r"\n\s{8}(?:private|public|protected|internal)\s", src[m.end():])
            body = src[m.end(): m.end() + (nxt.start() if nxt else len(src))]
            n = len(re.findall(r"Ui\.Primary\(", body))
            subs = len(re.findall(r"Ui\.Sub\(", body))
            tiles = len(re.findall(r"Ui\.Tile\(", body))
            branches = len(re.findall(r"\bif\s*\(|\belse\b", body))
            res.append(f"{rel(p)} {name}: 主ボタン {n} 個・ほかのボタン {subs} 個・入口 {tiles} 個(分かれ道 {branches})")
    return res


# ---------------------------------------------------------------- 患者の画面のルール(各ゲーム)
def rules_text(xaml_path):
    """RulesPanel の文字から、設定の枠(SettingsPanel)を除いたもの(2 画面のとき患者の画面に出る)。"""
    src = read(xaml_path)
    src = re.sub(r'xmlns(:\w+)?="[^"]*"', "", src)
    src = re.sub(r"\s(x|d|mc):", " ", src)
    try:
        root = ET.fromstring(src)
    except ET.ParseError as e:
        return f"(読めない: {e})", []
    panel = None
    for el in root.iter():
        if el.get("Name") == "RulesPanel":
            panel = el
    if panel is None:
        return "(RulesPanel なし)", []

    texts, sizes = [], []

    def walk(el):
        if el.get("Name") in ("SettingsPanel",):
            return
        if el.get("Visibility") == "Collapsed":
            return
        tag = el.tag.split("}")[-1]
        if tag == "TextBlock":
            t = el.get("Text") or ""
            for run in el.iter():
                if run.tag.split("}")[-1] == "Run":
                    t += run.get("Text") or ""
                if run.tag.split("}")[-1] == "LineBreak":
                    t += "\n"
            t = t.strip()
            if t:
                texts.append(t)
                try:
                    sizes.append(float(el.get("FontSize") or 0))
                except ValueError:
                    pass
        for ch in el:
            walk(ch)

    walk(panel)
    return "\n".join(texts), sizes


# ---------------------------------------------------------------- 設定の欄で見えている物
def visible_settings(xaml_path):
    src = read(xaml_path)
    src = re.sub(r'xmlns(:\w+)?="[^"]*"', "", src)
    src = re.sub(r"\s(x|d|mc):", " ", src)
    root = ET.fromstring(src)
    out = []
    for el in root.iter():
        if el.get("Name") == "SettingsPanel":
            def walk(e, hidden=False):
                h = hidden or e.get("Visibility") == "Collapsed"
                tag = e.tag.split("}")[-1]
                if tag == "TextBlock" and e.get("Text", "").endswith((":", ":")):
                    out.append(("(隠す) " if h else "") + e.get("Text"))
                if tag == "CheckBox" and e.get("Content"):
                    out.append(("(隠す) " if h else "") + "□ " + e.get("Content"))
                for c in e:
                    walk(c, h)
            walk(el)
    return out


def main():
    print("# 事実シート(成果物から自動で書き出した事実)\n")
    print("このシートは tools/eval/facts.py がリポジトリから機械的に書き出した。人は手で書き足していない。")
    print("行頭の「ファイル:行:」はその事実がある場所。\n")

    print("## 0. 全体")
    section("画面(Pages)と、各段階の主ボタン(緑)の数", build_methods())
    section("説明書・文書(docs/ と README)", [rel(p) + f"({len(read(p))} 文字、画像の参照 {len(re.findall(r'!\[|<img', read(p)))} 個)" for g in DOCS for p in files(g)])
    section("説明書の画像(docs/ の中の png/jpg)", [rel(p) for p in files("docs/**/*.png") + files("docs/**/*.jpg")][:40])
    section("アプリから説明書を開く所", grep(r"説明書|OpenManual|ManualPath|docs[\\/]manual", CS, limit=10))

    print("\n## A. 分かりやすさ")
    section("上の帯(手順の案内・ホーム・機器の状態)", grep(r"RefreshGuide\(\)|GuidePanel|HomeButton|DevicePanel", ["EyeContact/MainWindow.xaml*"], limit=10))
    section("各画面の手順(Steps)", grep(r"override string\[\] Steps", CS, ctx=3, limit=10))
    section("読み上げる文・患者への伝え方(ゲーム・計測)", grep(r"読み上げ|伝え方|教示|SpeakAsync|RulesText\(", CS, limit=14))
    section("計測の種類ごとの説明文(操作の画面)", grep(r'"silent" =>|"talk" =>|"media" =>', ["EyeContact/Pages/MeasurePage.cs"], limit=8))

    print("\n## B. 計測")
    section("カウントダウン", grep(r"Seconds\s*=|Chime\.(Tick|Start|End)\(|Countdown\.RunAsync|CountdownAsync", CS, limit=14))
    section("記録を始める所(合図の後か)", grep(r"Begin\(\);|EyeTrackRecorder\.Shared\.Begin|StartRecording\(", ["EyeContact/Pages/MeasurePage.cs"], ctx=1, limit=8))
    section("残り秒数・自動で止まる", grep(r"残り|remaining <= 0|StopAsync\(manual: false\)", ["EyeContact/Pages/MeasurePage.cs"], limit=8))
    section("計測時間(種類ごとの既定・覚える)", grep(r"DefaultSec|MeasureDurationSec|DurationSec\(", ["EyeContact/Core/*.cs", "EyeContact/Pages/MeasurePage.cs"], limit=10))
    section("較正の方法(既定・選び直し・覚える)", grep(r'Modes \{ get; \}|\("5", |\("glance"|CalibrationMode|public string Mode', ["EyeContact/Devices/CalibrationService.cs", "EyeContact/Core/AppSettings.cs"], limit=12))
    section("較正の画面で患者にしてもらうことの文", grep(r"印を|見てもらいます|見てください", ["EyeContact/Pages/MeasurePage.cs", "EyeContact/Devices/*.cs"], limit=8))
    section("視線を確かめる(見ている所に輪)", grep(r"ToggleGazeCheck|視線を確かめる", CS, limit=8))
    section("測り直しのおすすめ", grep(r"RetakeRecommended|測り直し", ["EyeContact/**/*.cs", "GazeAnalysisCore/Acquisition/RecordingQuality.cs"], limit=12))
    section("較正に失敗したときの文", grep(r"DescribeFailure|失敗しました|何度も失敗", ["EyeContact/Devices/CalibrationService.cs"], limit=8))
    section("やり直しを減らす手立て", grep(r"glance|一瞬|失敗した点|足りなければ印を足す|Extra", ["EyeContact/Devices/CalibrationService.cs", "GazeAnalysisCore/Acquisition/CalibrationPlan.cs"], limit=8))

    print("\n## C. トレーニング")
    games = {"持続性注意": "TrainingView", "記号抹消": "SymbolCancellationView", "後出しじゃんけん": "DelayedRpsView", "神経衰弱": "MemoryMatchView"}
    for label, view in games.items():
        xp = os.path.join(APP, "Training", view + ".xaml")
        if not os.path.exists(xp):
            print(f"\n### {label}: (画面なし)")
            continue
        text, sizes = rules_text(xp)
        print(f"\n### {label}: 患者の画面のルール({len(text.replace(chr(10), ''))} 文字、文字の大きさ {sorted(set(sizes))})\n")
        for l in text.split("\n"):
            print(f"> {l}")
        section(f"{label}: 設定の欄に出ている項目(「(隠す)」は画面に出さない)", visible_settings(xp))
        section(f"{label}: 練習", grep(r"Practice|練習", [f"EyeContact/Training/{view}.xaml*"], limit=6))
    section("練習の結果を残さない", grep(r"IsPractice|BeginPractice|練習の結果", ["EyeContact/Training/TrainingScreen.cs", "EyeContact/Pages/TrainingPage.cs"], limit=8))
    section("本番の前に数える(練習では数えない)", grep(r"CountdownAsync|if \(!practice", ["EyeContact/Training/*.cs"], limit=8))
    section("2 画面: 操作の物を操作の画面へ移す", grep(r"EnterSplit|Detach\(", ["EyeContact/Training/TrainingScreen.cs"], limit=8))
    section("視線: 端の扱い・累積注視・選ぶまでの時間", grep(r"DefaultEdge|Cumulative|GazeDwellSec|GazeCptDwellSec|GazeRpsDwellSec|CumulativeGraceSec", ["GazeTrainingCore/GazePipeline.cs"], limit=12))
    section("目を見失ったら止める", grep(r"IsPaused|見失", ["GazeTrainingCore/GazePipeline.cs", "EyeContact/Training/TrainingScreen.cs"], limit=8))
    section("ゲームの長さの設定(既定値)", grep(r'Name="(TaskDurationTextBox|DurationTextBox)"|Name="TrialCountCombo"|Name="CardCountCombo"|Name="GridSizeCombo"', XAML, ctx=0, limit=8))
    section("記号抹消の難しさ(記号の数・大きさ・ばらつき)", grep(r"GridSize|SymbolSize|大きさ|ばらつき|Jitter|jitter", ["EyeContact/Training/SymbolCancellation*", "GazeTrainingCore/SymbolCancellationTask.cs"], limit=10))
    section("休み・長さの目安", grep(r"休み|休憩|目安|疲れ", CS + XAML, limit=8))

    print("\n## D. 結果")
    section("患者に見せる結果画面の文", grep(r"ShowPatientResult|ShowResultOn|PatientResultText\.Change|おつかれさま|前回より|はじめての記録", CS, limit=16))
    section("成績を自動で保存する所", grep(r"ResultBook\.Append", CS, limit=10))
    section("前回との比較", grep(r"前回との比較|RefreshCompare|これまでの計測", CS, limit=8))
    section("Excel・PNG に保存", grep(r"SaveExcel|SaveFigure|PngBitmapEncoder", CS, limit=8))
    section("機器の状態表示", grep(r"Et5DotText\.Text|EyeDotText\.Text|CalDotText\.Text", CS, limit=8))
    section("Sota のつなぐ", grep(r"ConnectAsync|EnsureServerAsync|つなぐ", ["EyeContact/Sota/SotaService.cs", "EyeContact/Pages/SotaPage.cs"], limit=8))
    section("つながらないときの文", grep(r"つながりませんでした|つながっていません|確かめてください|見つかりません", CS, limit=12))
    section("Eye Tracker 5 の画面を自動で調べる", grep(r"Et5MonitorFinder\.FindAsync|FindAsync\(|Remember\(", ["EyeContact/Devices/Et5Monitor.cs", "EyeContact/Pages/*.cs"], limit=8))


if __name__ == "__main__":
    main()
