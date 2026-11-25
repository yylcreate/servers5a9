"""真实只读输入上的拒绝边界与重复应用检查；所有输出写入新目录。"""
import argparse
import copy
import json
import subprocess
from pathlib import Path


def main():
    parser = argparse.ArgumentParser()
    for name in ["dll", "source", "candidate", "applied_plan", "output"]:
        parser.add_argument(name, type=Path)
    args = parser.parse_args()
    args.output.mkdir(exist_ok=False)
    original = json.loads(args.applied_plan.read_text(encoding="utf-8-sig"))
    results = []

    def run(name, source, plan, expected_success=False, existing=False, fragment=None):
        plan_path = args.output / (name + ".plan.json")
        plan_path.write_text(json.dumps(plan, ensure_ascii=False), encoding="utf-8")
        output = args.output / name
        if existing:
            output.mkdir()
            (output / "marker").write_text("preserve", encoding="utf-8")
        result = subprocess.run(["dotnet", str(args.dll), "apply", str(source), str(output), str(plan_path)],
                                capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=180)
        text = result.stdout + result.stderr
        (args.output / (name + ".log")).write_text(text, encoding="utf-8")
        assert (result.returncode == 0) == expected_success, (name, text)
        if fragment:
            assert fragment in text, (name, text)
        assert not (output / "Script.fixed.pvf").exists(), name
        if existing:
            assert (output / "marker").read_text(encoding="utf-8") == "preserve"
        if expected_success:
            receipt = json.loads((output / "idempotence.json").read_text(encoding="utf-8-sig"))
            assert receipt["changed"] == 0 and receipt["alreadyApplied"] == len(plan["Entries"])
        results.append(dict(name=name, passed=True, exitCode=result.returncode))

    run("idempotence", args.candidate, original, expected_success=True)
    run("existing-output", args.source, original, existing=True, fragment="输出已存在")
    changed = copy.deepcopy(original); changed["SourceAnsiSha256"] = "0" * 64
    run("pool-conflict", args.source, changed, fragment="字符串池身份不匹配")
    changed = copy.deepcopy(original); changed["Entries"][0]["BeforeSha256"] = "0" * 64
    run("resource-conflict", args.source, changed, fragment="目标资源发生冲突")
    changed = copy.deepcopy(original); changed["RequiredPaths"].append("missing/test-dependency.stk")
    run("missing-dependency", args.source, changed, fragment="缺少依赖")
    changed = copy.deepcopy(original); changed["Entries"][0]["Edits"][0]["Index"] = 2147483647
    run("token-out-of-range", args.source, changed, fragment="token 编辑越界或重叠")
    changed = copy.deepcopy(original); changed["Entries"].append(changed["Entries"][0])
    run("duplicate-resource", args.source, changed, fragment="包含重复路径")
    unknown = args.output / "unknown-format.bin"; unknown.write_bytes(bytes(48))
    run("unknown-format", unknown, original, fragment="仅支持 protected_nkpi")
    (args.output / "results.json").write_text(json.dumps(dict(passed=True, tests=results), ensure_ascii=False, indent=2), encoding="utf-8")
    print("PASS_BOUNDARIES", len(results))


if __name__ == "__main__":
    main()
