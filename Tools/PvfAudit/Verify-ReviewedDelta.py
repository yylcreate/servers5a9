"""独立检查实际回读的语义保持、结构候选退出和门票成本。"""
import argparse
import json
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def semantic(token):
    return token["type"], token["str"]["text"] if token["type"] in (3, 6) else token["value"]


def field(tokens, name):
    positions = [i for i, token in enumerate(tokens) if semantic(token) == (3, "[" + name + "]")]
    assert len(positions) == 1, name
    result = []
    for token in tokens[positions[0] + 1:]:
        if token["type"] == 3:
            break
        result.append(token["value"])
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("task_root", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("验证输出已存在")
    evidence = args.task_root / "evidence"
    review = read(args.task_root / "patches/reviewed-actions.json")
    before_candidates = {row["path"] for row in read(evidence / "full-scan-source/candidates.json")}
    after_candidates = {row["path"] for row in read(evidence / "full-scan-candidate/candidates.json")}
    unicode_items = []
    structure = []
    price = None
    for row in review["entries"]:
        name = row["path"].replace("/", "_") + ".json"
        before = read(evidence / "structure-dump" / name)["tokens"]
        after = read(evidence / "candidate-dump" / name)["tokens"]
        if any(action["kind"] == "unicode" for action in row["actions"]):
            assert list(map(semantic, before)) == list(map(semantic, after)), row["path"]
            for action in row["actions"]:
                index = action["index"]
                assert before[index]["value"] % 2 == 0 and after[index]["value"] % 2 == 1
                assert after[index]["str"]["unicode"] and "\ufffd" not in after[index]["str"]["text"]
                original = bytes.fromhex(before[index]["str"]["hex"])
                assert original.decode("gb18030", "strict") == after[index]["str"]["text"]
            unicode_items.append(dict(path=row["path"], name=after[1]["str"]["text"], convertedStrings=len(row["actions"])))
        elif any(action["kind"] == "integer" for action in row["actions"]):
            assert len(before) == len(after)
            differing = [i for i in range(len(before)) if semantic(before[i]) != semantic(after[i])]
            assert differing == [row["actions"][0]["index"]]
            assert field(before, "need material") == [10093971, 50, 3262, 100]
            assert field(after, "need material") == [3341, 50, 3262, 100]
            assert field(before, "price") == field(after, "price") == [200000]
            price = dict(path=row["path"], gold=200000, materials=[[3341, 50], [3262, 100]], changedToken=differing[0])
        else:
            assert row["path"] in before_candidates and row["path"] not in after_candidates
            # 断肠盒仅删除7个占位token，其余结构修复不能改变任何数据token。
            excluded = set()
            if row["path"].endswith("chn_490001919.stk"):
                action = row["actions"][0]
                excluded.update(range(action["index"], action["index"] + action["count"]))
            assert [semantic(t) for i, t in enumerate(before) if t["type"] != 3 and i not in excluded] == [semantic(t) for t in after if t["type"] != 3]
            structure.append(row["path"])
    assert len(unicode_items) == 21 and len(structure) == 42 and price is not None
    assert before_candidates - after_candidates == set(structure) and not after_candidates - before_candidates
    args.output.write_text(json.dumps(dict(passed=True, unicodeItems=unicode_items, structureFixed=structure, antonPrice=price,
                                          remainingCandidates=len(after_candidates), gameplayTested=False), ensure_ascii=False, indent=2), encoding="utf-8")
    print("PASS_CONTRACTS structure=42 unicodeItems=21 anton=1")


if __name__ == "__main__":
    main()
