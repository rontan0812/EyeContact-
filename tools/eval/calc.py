#!/usr/bin/env python3
"""
採点表 第1版の「計算(C)」の確認点を、成果物から式で出す(人の判断に回さない)。
使い方: python3 tools/eval/calc.py <リポジトリ> > calc.json
(GazeSim を動かすので .NET SDK が要る)
"""
import glob
import json
import os
import re
import subprocess
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from facts import rules_text  # noqa: E402

ROOT = os.path.abspath(sys.argv[1] if len(sys.argv) > 1 else ".")


def read(p):
    with open(p, encoding="utf-8-sig") as f:
        return f.read()


def clamp(v, lo=0.0, hi=1.0):
    return max(lo, min(hi, v))


def method_body(src, name):
    m = re.search(r"\b" + re.escape(name) + r"\s*\(", src)
    if not m:
        return ""
    i = src.find("{", m.end())
    if i < 0:
        return ""
    depth = 0
    for j in range(i, len(src)):
        if src[j] == "{":
            depth += 1
        elif src[j] == "}":
            depth -= 1
            if depth == 0:
                return src[i:j + 1]
    return src[i:]


JARGON = ["AOI", "較正", "キャリブ", "ディストラクタ", "ターゲット", "グリッド", "誤抹消", "ドウェル", "カーソル",
          "滞在率", "正答率", "固視", "有効", "抹消"]


def jargon_in(text):
    return sorted({w for w in JARGON if w in text})


out = {}

# ---- B1・C3: カウントダウン ----
cd = os.path.join(ROOT, "EyeContact", "Core", "Countdown.cs")
if os.path.exists(cd):
    s = read(cd)
    m = re.search(r"Seconds\s*=\s*(\d+)", s)
    secs = int(m.group(1)) if m else None
    tick, start = "Chime.Tick()" in s, "Chime.Start()" in s
    black = "Brushes.Black" in s
    out["countdown"] = {"seconds": secs, "tick_sound": tick, "start_sound": start, "black": black,
                        "c_count": 1.0 if secs == 3 and black else 0.5 if secs else 0.0,
                        "c_sound": 1.0 if tick and start else 0.5 if (tick or start) else 0.0}
else:
    out["countdown"] = {"c_count": 0.0, "c_sound": 0.0}

# ---- A2 c2: 説明書の画面の画像 ----
manual_imgs = set()
for p in glob.glob(os.path.join(ROOT, "docs", "**", "*.md"), recursive=True) + glob.glob(os.path.join(ROOT, "docs", "**", "*.html"), recursive=True):
    if "manual" not in p.lower() and "説明書" not in p:
        continue
    for ref in re.findall(r"!\[[^\]]*\]\(([^)]+)\)|<img[^>]+src=\"([^\"]+)\"", read(p)):
        r = ref[0] or ref[1]
        full = os.path.normpath(os.path.join(os.path.dirname(p), r))
        if os.path.exists(full):
            manual_imgs.add(full)
out["manual"] = {"screen_images": len(manual_imgs), "c": round(clamp(len(manual_imgs) / 12), 3)}

# ---- B4 c2: 測り直しのおすすめ ----
rq = os.path.join(ROOT, "GazeAnalysisCore", "Acquisition", "RecordingQuality.cs")
rq_ok = os.path.exists(rq) and re.search(r"0\.2\b", read(rq)) and re.search(r"2(\.0)?\b", read(rq))
tests_ok = os.path.exists(os.path.join(ROOT, "GazeAnalysisCore.Tests", "RecordingQualityTests.cs"))
out["retake"] = {"thresholds_in_code": bool(rq_ok), "tests": tests_ok, "c": 1.0 if rq_ok and tests_ok else 0.5 if rq_ok else 0.0}

# ---- C2 c3・c4: 患者の画面のルール ----
views = {"持続性注意": "TrainingView", "記号抹消": "SymbolCancellationView", "後出しじゃんけん": "DelayedRpsView", "神経衰弱": "MemoryMatchView"}
lens, rule_jargon = {}, {}
for label, v in views.items():
    p = os.path.join(ROOT, "EyeContact", "Training", v + ".xaml")
    text, _ = rules_text(p) if os.path.exists(p) else ("", [])
    body = "\n".join(text.split("\n")[1:])   # 1 行目は題名
    lens[label] = len(body.replace("\n", ""))
    rule_jargon[label] = jargon_in(body)
L = sum(lens.values()) / max(1, len(lens))
k_rules = len(set(w for ws in rule_jargon.values() for w in ws))
out["rules"] = {"chars": lens, "mean_chars": round(L, 1), "c_length": round(clamp((260 - L) / 160), 3),
                "jargon": rule_jargon, "jargon_kinds": k_rules, "c_jargon": round(clamp(1 - k_rules / 4), 3)}

# ---- D1 c2: 患者に見せる結果の文の専門用語 ----
patient_texts = []
for f, names in [("EyeContact/Pages/TrainingPage.cs", ["PatientNumbers"]),
                 ("EyeContact/Pages/MeasurePage.cs", ["ShowPatientResult", "Change"]),
                 ("EyeContact/Pages/ResultsPage.cs", ["ShowPatient"]),
                 ("EyeContact/Training/TrainingScreen.cs", ["BuildEndOverlay"])]:
    p = os.path.join(ROOT, f)
    if not os.path.exists(p):
        continue
    src = read(p)
    for n in names:
        body = method_body(src, "void " + n) or method_body(src, n)
        # 成績の Excel の見出し(比べるために読むだけで、患者には見せない)を除く
        body = re.sub(r'(Number|Same|TryGetValue|Read)\([^;]*?\)', '', body)
        patient_texts += re.findall(r'"((?:[^"\\]|\\.)*)"', body)
rp = os.path.join(ROOT, "EyeContact/Pages/ResultsPage.cs")
if os.path.exists(rp) and re.search(r'Name = \$"AOI \{id\}"', read(rp)) and "Aoi.Name" in method_body(read(rp), "void ShowPatient"):
    patient_texts.append("AOI(描いた AOI の既定の名前が、そのまま患者の画面に出る)")
jr = jargon_in("\n".join(patient_texts))
out["patient_result"] = {"jargon": jr, "c": round(clamp(1 - len(jr) / 4), 3)}

# ---- C7 c1: 最短に設定できる長さ ----
def min_len():
    res = {}
    tv = os.path.join(ROOT, "EyeContact/Training/TrainingView.xaml.cs")
    res["持続性注意"] = 10 if os.path.exists(tv) and "duration <= 0" in read(tv) else 300
    sv = os.path.join(ROOT, "EyeContact/Training/SymbolCancellationView.xaml.cs")
    res["記号抹消"] = 10 if os.path.exists(sv) and "duration <= 0" in read(sv) else 120
    rx = os.path.join(ROOT, "EyeContact/Training/DelayedRpsView.xaml")
    trials = [int(t) for t in re.findall(r'Tag="(\d+)"', re.search(r'Name="TrialCountCombo".*?</ComboBox>', read(rx), re.S).group(0))] if os.path.exists(rx) else [30]
    res["後出しじゃんけん"] = min(trials) * 4
    mx = os.path.join(ROOT, "EyeContact/Training/MemoryMatchView.xaml")
    cards = [int(a) * int(b) for a, b in re.findall(r'Tag="(\d+)x(\d+)"', re.search(r'Name="CardCountCombo".*?</ComboBox>', read(mx), re.S).group(0))] if os.path.exists(mx) else [16]
    res["神経衰弱"] = min(cards) * 5
    return res
ml = min_len()
out["min_length"] = {"sec": ml, "c": round(sum(clamp((180 - v) / 120) for v in ml.values()) / len(ml), 3)}

# ---- C4・C5: 模擬の視線 ----
sim = os.path.join(ROOT, "tools", "eval", "GazeSim")
def run_sim(*args):
    r = subprocess.run(["dotnet", "run", "-c", "Release", "--project", sim, "--", *map(str, args)], capture_output=True, text=True, timeout=900)
    txt = r.stdout[r.stdout.find("{"):]
    return json.loads(txt)
default = run_sim(10, 6, 4, 4)
dense = run_sim(12, 7, 6, 5)
f = lambda s: clamp((s - 0.6) / 0.35)
out["gaze_sim"] = {
    "default": default, "dense": dense,
    "c4_c1": round(f(default["symbol_edge"]["ok_mean"]), 3),
    "c4_c2": round(f(default["memory_edge"]["ok_mean"]), 3),
    "c4_c3": round(clamp(1 - max(default["symbol_edge"]["wrong_mean"], default["memory_edge"]["wrong_mean"], dense["symbol_edge"]["wrong_mean"], dense["memory_edge"]["wrong_mean"]) / 0.05), 3),
    "c4_c4": round(f((dense["symbol_edge"]["ok_mean"] + dense["memory_edge"]["ok_mean"]) / 2), 3),
    "c5_c1": round(f((default["symbol_squint"]["ok_mean"] + default["memory_squint"]["ok_mean"]) / 2), 3),
}

print(json.dumps(out, ensure_ascii=False, indent=2))
