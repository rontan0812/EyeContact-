#!/usr/bin/env python3
"""
採点表 第1版の集計。評価者(事実シート F・画像 I)の JSON と計算(calc.json)を合わせて、項目の点・合計点・3 段階の判定・ぶれを出す。
使い方: python3 tools/eval/score.py <回のフォルダ>   (フォルダには assign.json・F*.json・I*.json・calc_<案>.json を置く)
"""
import glob
import json
import os
import statistics
import sys

# 確認点ごとの評価者(rubric_v1.md の表と同じ)。H は未評価。
ASSIGN = {
    "A1": ["I", "F", "I", "H", "I"], "A2": ["F", "C", "F", "I", "F"], "A3": ["F", "F", "F", "I", "F"],
    "B1": ["C", "C", "F", "I", "I"], "B2": ["I", "F", "F", "F", "I"], "B3": ["F", "I", "F", "I", "I"],
    "B4": ["F", "C", "F", "F", "F"], "C1": ["F", "F", "I", "F", "F"], "C2": ["F", "I", "C", "C", "I"],
    "C3": ["C", "C", "I", "F", "I"], "C4": ["C", "C", "C", "C", "F"], "C5": ["C", "F", "F", "H", "F"],
    "C6": ["I", "I", "F", "I", "I"], "C7": ["C", "F", "F", "F", "F"], "C8": ["F", "F", "F", "I", "F"],
    "D1": ["I", "C", "F", "F", "I"], "D2": ["F", "F", "F", "I", "I"], "D3": ["I", "F", "F", "F", "I"],
}
ITEMS = list(ASSIGN)


def calc_value(calc, item, k):
    """計算の確認点の値(k は 0〜3)。"""
    g = calc.get("gaze_sim", {})
    table = {
        ("A2", 1): calc.get("manual", {}).get("c"),
        ("B1", 0): calc.get("countdown", {}).get("c_count"), ("B1", 1): calc.get("countdown", {}).get("c_sound"),
        ("C3", 0): calc.get("countdown", {}).get("c_count"), ("C3", 1): calc.get("countdown", {}).get("c_sound"),
        ("B4", 1): calc.get("retake", {}).get("c"),
        ("C2", 2): calc.get("rules", {}).get("c_length"), ("C2", 3): calc.get("rules", {}).get("c_jargon"),
        ("D1", 1): calc.get("patient_result", {}).get("c"),
        ("C4", 0): g.get("c4_c1"), ("C4", 1): g.get("c4_c2"), ("C4", 2): g.get("c4_c3"), ("C4", 3): g.get("c4_c4"),
        ("C5", 0): g.get("c5_c1"), ("C7", 0): calc.get("min_length", {}).get("c"),
    }
    return table.get((item, k))


def item_score(cs, imp):
    vals = [c for c in cs if c is not None]
    base = sum(vals) / len(vals) if vals else 0.0
    return 0.8 * base + 0.2 * (imp if imp is not None else base)


def verdict(cs):
    vals = [c for c in cs if c is not None]
    if vals and all(v >= 0.999 for v in vals):
        return "改善できた"
    if any(v >= 0.5 for v in vals):
        return "一部改善"
    return "改善できていない"


def main(folder):
    plans = json.load(open(os.path.join(folder, "plans.json"), encoding="utf-8"))   # {"A": "P0", ...}
    f_files = sorted(glob.glob(os.path.join(folder, "F*.json")))
    i_files = sorted(glob.glob(os.path.join(folder, "I*.json")))
    F = [json.load(open(p, encoding="utf-8")) for p in f_files]
    I = [json.load(open(p, encoding="utf-8")) for p in i_files]
    out = {"plans": plans, "evaluators": {"F": [os.path.basename(p) for p in f_files], "I": [os.path.basename(p) for p in i_files]}, "result": {}}

    for label, plan in plans.items():
        calc = json.load(open(os.path.join(folder, f"calc_{label}.json"), encoding="utf-8"))
        key = f"案{label}"
        # 評価者の組み合わせごと(F の i 番目 × I の i 番目)に合計を出し、ぶれを見る
        per_combo = []
        items = {}
        for item in ITEMS:
            a = ASSIGN[item]
            cs_mean = []
            for k in range(4):
                if a[k] == "C":
                    cs_mean.append(calc_value(calc, item, k))
                elif a[k] == "H":
                    cs_mean.append(None)
                else:
                    src = F if a[k] == "F" else I
                    vals = [s[key][item]["c"][f"c{k + 1}"] for s in src if key in s and item in s[key] and s[key][item].get("c", {}).get(f"c{k + 1}") is not None]
                    cs_mean.append(statistics.mean(vals) if vals else None)
            src = F if a[4] == "F" else I
            imps = [s[key][item]["imp"] for s in src if key in s and item in s[key] and s[key][item].get("imp") is not None]
            imp = statistics.mean(imps) if imps else None
            items[item] = {"c": cs_mean, "imp": imp, "score": round(item_score(cs_mean, imp), 3), "verdict": verdict(cs_mean),
                           "unevaluated": [f"c{k + 1}" for k in range(4) if a[k] == "H"]}
        total = sum(v["score"] for v in items.values()) * 100 / len(ITEMS)

        n = max(len(F), len(I))
        for e in range(n):
            f = F[e % len(F)] if F else {}
            i = I[e % len(I)] if I else {}
            s = 0
            for item in ITEMS:
                a = ASSIGN[item]
                cs = []
                for k in range(4):
                    if a[k] == "C":
                        cs.append(calc_value(calc, item, k))
                    elif a[k] == "H":
                        cs.append(None)
                    else:
                        src = f if a[k] == "F" else i
                        cs.append(src.get(key, {}).get(item, {}).get("c", {}).get(f"c{k + 1}"))
                src = f if a[4] == "F" else i
                s += item_score(cs, src.get(key, {}).get(item, {}).get("imp"))
            per_combo.append(s * 100 / len(ITEMS))
        out["result"][label] = {
            "plan": plan, "total": round(total, 1),
            "per_evaluator_totals": [round(x, 1) for x in per_combo],
            "sd": round(statistics.stdev(per_combo), 2) if len(per_combo) > 1 else None,
            "items": items,
            "verdicts": {v: sum(1 for x in items.values() if x["verdict"] == v) for v in ["改善できた", "一部改善", "改善できていない"]},
            "more": [s.get(key, {}).get("more") for s in F + I if s.get(key, {}).get("more")],
        }
    json.dump(out, open(os.path.join(folder, "score.json"), "w", encoding="utf-8"), ensure_ascii=False, indent=1)
    for label, r in out["result"].items():
        print(f"案{label} ({r['plan']}): {r['total']} 点  評価者ごと {r['per_evaluator_totals']}  ぶれ(SD) {r['sd']}  判定 {r['verdicts']}")
        print("  " + "  ".join(f"{k}:{v['score']:.2f}" for k, v in r["items"].items()))


if __name__ == "__main__":
    main(sys.argv[1])
