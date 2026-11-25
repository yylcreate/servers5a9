"""从人工逐项审阅的 token 操作生成绑定当前字符串池的差量；不读取或摘要整个 PVF。"""
import argparse
import hashlib
import json
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("dump", type=Path)
    parser.add_argument("review", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("输出清单已存在")
    review = json.loads(args.review.read_text(encoding="utf-8-sig"))
    pools = json.loads((args.dump / "string-pools.json").read_text(encoding="utf-8-sig"))
    plan = dict(sourceAnsiSha256=pools["ansiSha256"], sourceWideSha256=pools["wideSha256"],
                requiredPaths=review["requiredPaths"], entries=[])
    for row in review["entries"]:
        name = row["path"].replace("/", "_")
        data = json.loads((args.dump / (name + ".json")).read_text(encoding="utf-8-sig"))
        raw = (args.dump / (name + ".raw")).read_bytes()
        digest = hashlib.sha256(raw).hexdigest()
        if data["sha256"] != digest or len(raw) != len(data["tokens"]) * 5:
            raise ValueError("证据 raw 与 token 导出不匹配")
        tokens = data["tokens"]
        operations = []
        for action in row["actions"]:
            index = action["index"]
            if action["kind"] == "delete":
                count = action.get("count", 1)
                operations.append(dict(index=index, deleteCount=count, tokens=[]))
            elif action["kind"] == "tag":
                candidates = [t for t in tokens if t["type"] == 3 and t["str"]["text"] == action["text"]]
                if not candidates:
                    raise ValueError("找不到可复用的同包标签: " + action["text"])
                operations.append(dict(index=index, deleteCount=action.get("deleteCount", 1),
                                       tokens=[dict(type=3, value=candidates[0]["value"])]))
            elif action["kind"] == "integer":
                if tokens[index]["type"] != 0 or tokens[index]["value"] != action["before"]:
                    raise ValueError("整数前值不匹配")
                operations.append(dict(index=index, deleteCount=1, tokens=[dict(type=0, value=action["after"])]))
            elif action["kind"] == "unicode":
                token = tokens[index]
                s = token["str"]
                if token["type"] != 6 or s["unicode"]:
                    raise ValueError("仅接受 ANSI 类型6显示字符串")
                original = bytes.fromhex(s["hex"])
                try:
                    original.decode("utf-8", errors="strict")
                except UnicodeDecodeError:
                    pass
                else:
                    raise ValueError("原字符串已经是有效 UTF-8")
                text = original.decode("gb18030", errors="strict")
                if text != s["text"] or text.encode("gb18030", errors="strict") != original or "\ufffd" in text:
                    raise ValueError("无法无损恢复中文")
                operations.append(dict(index=index, deleteCount=1, tokens=[dict(type=6, value=0, newWideText=text)]))
            else:
                raise ValueError("未知审阅操作")
        if not operations:
            raise ValueError("无修改操作")
        plan["entries"].append(dict(path=row["path"], beforeSha256=digest, reason=row["reason"], edits=operations))
    args.output.write_text(json.dumps(plan, ensure_ascii=False, indent=2), encoding="utf-8")
    print("PREPARED", len(plan["entries"]))


if __name__ == "__main__":
    main()
