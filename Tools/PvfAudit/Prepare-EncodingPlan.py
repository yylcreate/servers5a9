"""把全包可严格往返的旧编码引用转换为Unicode差量，不改字符串实际内容。"""
import argparse
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("audit", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("输出已存在")
    summary = json.loads((args.audit / "summary.json").read_text(encoding="utf-8-sig"))
    entries = []
    references = 0
    for line in (args.audit / "eligible.jsonl").open(encoding="utf-8"):
        row = json.loads(line)
        edits = []
        seen = set()
        for edit in row["edits"]:
            assert edit["type"] == 6 and edit["value"] >= 0 and edit["value"] % 2 == 0
            assert edit["index"] not in seen
            seen.add(edit["index"])
            raw = bytes.fromhex(edit["hex"])
            try:
                raw.decode("utf-8", "strict")
            except UnicodeDecodeError:
                pass
            else:
                raise ValueError("原字符串已是合法UTF-8")
            text = raw.decode("gb18030", "strict")
            assert text == edit["text"] and text.encode("gb18030", "strict") == raw and "\ufffd" not in text
            edits.append(dict(index=edit["index"], deleteCount=1, tokens=[dict(type=6, value=0, newWideText=text)]))
            references += 1
        assert edits
        entries.append(dict(path=row["path"], beforeSha256=row["beforeSha256"],
                            reason="全包旧编码统一：GB18030严格往返的类型6字符串转Unicode，文字、类型、数值、顺序和重复声明保持。", edits=edits))
    assert len(entries) == summary["filesWithEligible"] and references == summary["eligibleReferences"]
    assert len({e["path"] for e in entries}) == len(entries)
    result = dict(sourceAnsiSha256=summary["sourceAnsiSha256"], sourceWideSha256=summary["sourceWideSha256"],
                  requiredPaths=[], entries=entries)
    args.output.write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding="utf-8")
    print("PREPARED_ENCODING", len(entries), "resources", references, "references")


if __name__ == "__main__":
    main()
