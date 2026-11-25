"""仅撤销54个神器进图变身内部显示模板，保留真实装扮与职业BUFF动画。"""
import argparse
import base64
import hashlib
import json
from pathlib import Path

IDS = set(range(497900001, 497900055))
PATHS = {f'equipment/95jp_runtime_artifact/{ident}.equ' for ident in IDS}
INDEX = 'equipment/equipment.lst'


def require(value, message):
    if not value:
        raise ValueError(message)


def rows(path):
    result = {}
    for line in Path(path).open(encoding='utf-8-sig'):
        row = json.loads(line)
        require(row['path'] not in result, 'Duplicate input path')
        result[row['path']] = row
    return result


def raw_digest(record):
    raw = base64.b64decode(record['raw_base64'], validate=True)
    digest = hashlib.sha256(raw).hexdigest()
    require(digest == record['expected_before_sha256'], f'Raw digest mismatch: {record["path"]}')
    return digest


def save(path, data):
    Path(path).write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def save_rows(path, data):
    Path(path).write_text(''.join(json.dumps(row, ensure_ascii=False, separators=(',', ':')) + '\n' for row in data), encoding='utf-8')


def strip_index(record):
    tokens = record['tokens']
    raw = base64.b64decode(record['raw_base64'], validate=True)
    require(len(raw) == len(tokens) * 5 and len(tokens) % 2 == 0, 'Invalid index raw length')
    require(hashlib.sha256(raw).hexdigest() == record['expected_before_sha256'], 'Index before raw mismatch')
    kept_tokens, kept_raw, deleted = [], [], []
    for at in range(0, len(tokens), 2):
        ident, path = tokens[at:at + 2]
        require(ident['type'] == 0 and path['type'] == 6, 'Invalid index pair')
        for offset, token in enumerate((ident, path), at):
            chunk = raw[offset * 5:(offset + 1) * 5]
            require(chunk[0] == token['type'] and int.from_bytes(chunk[1:], 'little') == token['number'], 'Index token/raw mismatch')
        full = 'equipment/' + path['text'].lower().replace('\\', '/')
        if ident['number'] in IDS or full in PATHS:
            require(ident['number'] in IDS and full == f'equipment/95jp_runtime_artifact/{ident["number"]}.equ', 'Internal index binding changed')
            require(ident['number'] not in deleted, 'Duplicate internal template registration')
            deleted.append(ident['number'])
        else:
            kept_tokens.extend([ident, path])
            kept_raw.append(raw[at * 5:(at + 2) * 5])
    require(set(deleted) == IDS, 'Missing internal template registration')
    after = dict(record, tokens=kept_tokens, raw_base64=base64.b64encode(b''.join(kept_raw)).decode('ascii'))
    require(len(tokens) - len(kept_tokens) == 108, 'Unexpected registration removal count')
    return after


def prepare(args):
    before = rows(args.before)
    require(PATHS <= before.keys() and INDEX in before, 'Incomplete baseline targets')
    require(all(not row.get('missing') for row in before.values()), 'Missing baseline record')
    for path in PATHS:
        raw = base64.b64decode(before[path]['raw_base64'], validate=True)
        require(hashlib.sha256(raw).hexdigest() == before[path]['expected_before_sha256'], 'Template before raw mismatch')
    index = strip_index(before[INDEX])
    output = Path(args.out)
    require(not output.exists(), 'Output directory exists')
    output.mkdir()
    save_rows(output / 'plan.jsonl', [index])
    save(output / 'delete-paths.json', sorted(PATHS))
    save_rows(output / 'delete-guards.jsonl', [dict(path=path, delete=True, expected_before_sha256=before[path]['expected_before_sha256']) for path in sorted(PATHS)])
    save(output / 'scope.json', dict(item=15, replaced=[INDEX], deleted=sorted(PATHS),
         appended=0, removedIndexPairs=54, removedIndexTokens=108,
         protectedPaths=sorted(set(before) - PATHS - {INDEX}),
         preserveItem14All52Groups=True, originalAvatarWrites=0, otherRegistryWrites=0,
         aniAlsImgNpkWrites=0, policy='Withdraw internal templates only; keep original members, all BUFF/normal/motion effects and shared resources.'))
    print(f'PREPARED replacements=1 deleted=54 protected={len(before) - 55}')


def verify(args):
    before, after = rows(args.before), rows(args.after)
    require(set(before) == set(after), 'Readback target set differs')
    before_raw_count = 0
    for row in before.values():
        if 'raw_base64' in row:
            raw_digest(row)
            before_raw_count += 1
    expected_index = strip_index(before[INDEX])
    raw_index = base64.b64decode(expected_index['raw_base64'], validate=True)
    for path, row in before.items():
        actual = after[path]
        if path in PATHS:
            require(actual.get('missing') is True, f'Internal template still present: {path}')
        else:
            require(not actual.get('missing'), f'Protected resource missing: {path}')
            expected_hash = hashlib.sha256(raw_index).hexdigest() if path == INDEX else row['expected_before_sha256']
            require(actual['data_type'] == row['data_type'], f'Data type changed: {path}')
            require(raw_digest(actual) == expected_hash, f'Unexpected raw change: {path}')
    # 所有原生注册均原样保持；库存索引仅撤54内部显示编号及对应路径。
    save(Path(args.out) / 'verification-receipt.json', dict(status='PASS', item=15,
         readbackTargets=len(after), replaced=1, deleted=54, appended=0,
         protectedRawUnchanged=len(before) - 55, removedIndexPairs=54,
         beforeRawRecomputed=before_raw_count, beforeDigestOnly=len(before) - before_raw_count,
         afterRawRecomputed=len(after) - 54,
         preserveItem14All52Groups=True, originalAvatarWrites=0,
         aniAlsImgNpkWrites=0, gameStarted=False, deployed=False))
    print(f'PASS readback={len(after)} replaced=1 deleted=54 protected={len(before) - 55}')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('mode', choices=['prepare', 'verify'])
    parser.add_argument('--before', required=True)
    parser.add_argument('--out', required=True)
    parser.add_argument('--after')
    args = parser.parse_args()
    if args.mode == 'prepare':
        prepare(args)
    else:
        require(args.after, 'Candidate readback required')
        verify(args)


if __name__ == '__main__':
    main()
