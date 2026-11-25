"""Prepare and verify the reviewed item-14 rollback using exact PVF records."""
import argparse
import base64
import copy
import hashlib
import json
from pathlib import Path

SET_IDS = set(range(50109, 50159)) | {50214, 50215}
APD_IDS = set(range(30002, 30054))
LINK_TAGS = {'[effect part set index]', '[reference effect part set index]'}
SET_TABLE = 'etc/equipmenteffectset.etc'
APD_TABLE = 'appendage/appendage.lst'


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load(path):
    return json.loads(Path(path).read_text(encoding='utf-8-sig'))


def rows(path):
    result = {}
    with Path(path).open(encoding='utf-8-sig') as stream:
        for line in stream:
            row = json.loads(line)
            require(row['path'] not in result, 'Duplicate input path')
            result[row['path']] = row
    return result


def dump(path, value):
    Path(path).write_text(json.dumps(value, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def dump_rows(path, values):
    Path(path).write_text(''.join(json.dumps(row, ensure_ascii=False, separators=(',', ':')) + '\n' for row in values), encoding='utf-8')


def semantic(tokens):
    return [(t['type'], t.get('text', '') if t['type'] in (3, 6) else t.get('number', 0)) for t in tokens]


def retained_raw(before, after):
    raw = base64.b64decode(before['raw_base64'], validate=True)
    require(len(raw) == len(before['tokens']) * 5, 'Raw token length mismatch')
    require(hashlib.sha256(raw).hexdigest() == before['expected_before_sha256'], 'Raw baseline hash mismatch')
    index = 0
    retained = []
    for token in after:
        while index < len(before['tokens']) and before['tokens'][index] != token:
            index += 1
        require(index < len(before['tokens']), 'Rollback must only remove existing tokens')
        retained.append(raw[index * 5:index * 5 + 5])
        index += 1
    return base64.b64encode(b''.join(retained)).decode('ascii')


def sections(tokens):
    starts = [i for i, token in enumerate(tokens) if token['type'] == 3]
    starts = sorted({0, len(tokens), *starts})
    return [tokens[start:end] for start, end in zip(starts, starts[1:])]


def strip_links(tokens):
    result, removed = [], []
    for block in sections(tokens):
        if block[0].get('text') not in LINK_TAGS:
            result.extend(block)
            continue
        require(all(t['type'] == 0 for t in block[1:]), 'Non-integer effect link')
        keep = [t for t in block[1:] if t['number'] not in SET_IDS]
        removed.extend(t['number'] for t in block[1:] if t['number'] in SET_IDS)
        if keep:
            result.extend([block[0], *keep])
    return result, removed


def strip_sets(tokens, definition_paths):
    result, removed = [], []
    index = 0
    while index < len(tokens):
        token = tokens[index]
        if token.get('text') == '[effect equipment part set]':
            end = index + 1
            while end < len(tokens) and tokens[end].get('text') != '[/effect equipment part set]':
                end += 1
            require(end < len(tokens), 'Unclosed effect set')
            block = tokens[index:end + 1]
            require(len(block) >= 4 and block[1]['type'] == 0, 'Invalid effect set header')
            ident = block[1]['number']
            if ident in SET_IDS:
                expected = f'equipment/character/partset/95jp_visual/unique_buff_{ident}.equ'
                require(expected in definition_paths and block[2]['text'] == expected.removeprefix('equipment/'), 'Effect set binding drift')
                require(ident not in removed, 'Duplicate target set')
                removed.append(ident)
            else:
                result.extend(block)
            index = end + 1
        else:
            result.append(token)
            index += 1
    require(set(removed) == SET_IDS, 'Missing target effect registration')
    return result


def strip_appendages(tokens):
    require(len(tokens) % 2 == 0, 'Odd appendage index')
    result, removed = [], []
    for index in range(0, len(tokens), 2):
        number, path = tokens[index:index + 2]
        require(number['type'] == 0 and path['type'] == 6, 'Invalid appendage index pair')
        ident = number['number']
        if ident in APD_IDS:
            require(path['text'] == f'95jp_avatar_visual/unique_buff_{ident}.apd', 'Appendage binding drift')
            require(ident not in removed, 'Duplicate target appendage')
            removed.append(ident)
        else:
            result.extend([number, path])
    require(set(removed) == APD_IDS, 'Missing target appendage registration')
    return result


def check_dedicated(actual, expected, deleted):
    for path in deleted:
        require(path in expected and not actual[path].get('missing'), 'Unproven dedicated node')
        require(semantic(actual[path]['tokens']) == semantic(expected[path]['tokens']), f'Dedicated node changed: {path}')


def prepare(args):
    boundary = load(args.boundary)
    actual = rows(args.before)
    expected = rows(args.initial_plan)
    extra = rows(args.extra_plan)
    expected.update(extra)
    require(set(boundary['setIds']) == SET_IDS and set(boundary['appendageIds']) == APD_IDS, 'Rollback ID scope changed')
    require(len(boundary['originalMembers']) == 416 and len(boundary['runtimeTemplates']) == 54, 'Member scope changed')
    deleted = sorted(boundary['definitions'] + boundary['appendages'])
    expected_deletes = {f'equipment/character/partset/95jp_visual/unique_buff_{ident}.equ' for ident in SET_IDS}
    expected_deletes |= {f'appendage/95jp_avatar_visual/unique_buff_{ident}.apd' for ident in APD_IDS}
    require(set(deleted) == expected_deletes, 'Dedicated delete paths changed')
    require(set(boundary['runtimeTemplates']) == {f'equipment/95jp_runtime_artifact/{ident}.equ' for ident in range(497900001, 497900055)}, 'Runtime template paths changed')
    require(len(deleted) == 104 and not (set(deleted) & set(boundary['protected'])), 'Unsafe delete scope')
    require(all(not r.get('missing') for r in actual.values()), 'Missing baseline record')
    check_dedicated(actual, expected, deleted)
    member_sets = {}
    for cohort in boundary['cohorts']:
        ident = cohort.get('setId', cohort.get('buffSetId'))
        require(ident in SET_IDS, 'Unexpected cohort ID')
        for member in cohort['members']:
            require(member not in member_sets, 'Overlapping source cohorts')
            member_sets[member] = ident
    require(set(member_sets) == set(boundary['originalMembers']), 'Original member paths changed')
    changed, details = {}, []
    for path in boundary['originalMembers'] + boundary['runtimeTemplates']:
        record = actual[path]
        tokens, removed = strip_links(record['tokens'])
        source = boundary['runtimeSources'].get(path, path)
        expected_removed = [member_sets[source]] if source in member_sets else []
        require(removed == expected_removed, f'Member cohort mismatch: {path}')
        if not removed:
            require(path in boundary['runtimeTemplates'], 'Original member lacks target link')
            continue
        require(len(record['tokens']) - len(tokens) == 2, 'Unexpected non-link change')
        after = copy.deepcopy(record)
        after['tokens'] = tokens
        after['raw_base64'] = retained_raw(record, tokens)
        changed[path] = after
        details.append(dict(path=path, removedSetId=removed[0], removedTokens=2,
                            before=record['expected_before_sha256'], runtime=path in boundary['runtimeTemplates']))
    for path, tokens in [(SET_TABLE, strip_sets(actual[SET_TABLE]['tokens'], deleted)),
                         (APD_TABLE, strip_appendages(actual[APD_TABLE]['tokens']))]:
        record = copy.deepcopy(actual[path])
        record['tokens'] = tokens
        record['raw_base64'] = retained_raw(actual[path], tokens)
        changed[path] = record
    require(len(changed) == 454 and len(details) == 452, 'Unexpected original/runtime affected member count')
    # 原生节点与非14效果必须逐token保留；只有452个成员引用和两个索引可变。
    for path, record in actual.items():
        if path in deleted:
            continue
        after = changed.get(path, record)
        require(not strip_links(after['tokens'])[1], f'Remaining item-14 membership: {path}')
        if path in boundary['protected']:
            require(path not in changed, f'Protected node targeted: {path}')
    output = Path(args.out)
    output.mkdir(exist_ok=True)
    require(not (output / 'plan.jsonl').exists(), 'Plan already exists')
    dump_rows(output / 'plan.jsonl', [changed[path] for path in sorted(changed)])
    dump(output / 'delete-paths.json', deleted)
    dump_rows(output / 'delete-guards.jsonl', [dict(path=path, delete=True, expected_before_sha256=actual[path]['expected_before_sha256']) for path in deleted])
    dump(output / 'changed-paths.json', sorted(changed))
    dump(output / 'member-changes.json', details)
    dump(output / 'preparation-receipt.json', dict(
        base=boundary['base'], baseBytes=boundary['baseBytes'], replacements=len(changed),
        deleted=len(deleted), appended=0, originalMembers=416, runtimeTemplatesChecked=54,
        runtimeTemplatesChanged=36, runtimeTemplatesRawPreserved=18,
        removedMemberTokens=sum(r['removedTokens'] for r in details),
        protectedPaths=boundary['protected'], removedSetIds=sorted(SET_IDS), removedAppendageIds=sorted(APD_IDS),
        remainingMembershipReferences=0, preservedExtraMoveSets=[50216, 50217],
        preservedExtraAdditionalIds=[275, 276], aniAlsImgNpkWrites=0,
        planSha256=hashlib.sha256((output / 'plan.jsonl').read_bytes()).hexdigest()))
    print(f'PREPARED replacements={len(changed)} deleted={len(deleted)} appended=0')


def verify(args):
    boundary = load(args.boundary)
    before, after, plan = rows(args.before), rows(args.after), rows(Path(args.out) / 'plan.jsonl')
    deleted = set(load(Path(args.out) / 'delete-paths.json'))
    require(set(before) == set(after), 'Readback target set changed')
    for path, record in before.items():
        current = after[path]
        if path in deleted:
            require(current.get('missing') is True, f'Deleted node still exists: {path}')
            continue
        require(not current.get('missing'), f'Retained node disappeared: {path}')
        expected = plan.get(path, record)
        require(semantic(current['tokens']) == semantic(expected['tokens']), f'Semantic readback mismatch: {path}')
        expected_raw = base64.b64decode(expected['raw_base64'], validate=True)
        require(hashlib.sha256(expected_raw).hexdigest() == current['expected_before_sha256'], f'Raw readback mismatch: {path}')
        if path not in plan:
            require(record['expected_before_sha256'] == current['expected_before_sha256'], f'Untargeted raw changed: {path}')
        require(not strip_links(current['tokens'])[1], f'Remaining target membership: {path}')
    # 两张全局注册表完整对照其余项，而非只检查目标ID消失。
    require(semantic(after[SET_TABLE]['tokens']) == semantic(strip_sets(before[SET_TABLE]['tokens'], deleted)), 'Unrelated effect registration changed')
    require(semantic(after[APD_TABLE]['tokens']) == semantic(strip_appendages(before[APD_TABLE]['tokens'])), 'Unrelated appendage registration changed')
    dump(Path(args.out) / 'verification-receipt.json', dict(
        status='PASS', readbackTargets=len(after), changed=len(plan), deleted=len(deleted),
        retainedRawEqual=sum(path not in plan and path not in deleted for path in before),
        remainingMembershipReferences=0, allOtherSetRegistrationsPreserved=True,
        allOtherAppendageRegistrationsPreserved=True, gameStarted=False, deployed=False,
        aniAlsImgNpkWrites=0, protectedPaths=boundary['protected']))
    print(f'PASS targets={len(after)} changed={len(plan)} deleted={len(deleted)}')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('mode', choices=['prepare', 'verify'])
    parser.add_argument('--boundary', required=True)
    parser.add_argument('--before', required=True)
    parser.add_argument('--out', required=True)
    parser.add_argument('--initial-plan')
    parser.add_argument('--extra-plan')
    parser.add_argument('--after')
    args = parser.parse_args()
    if args.mode == 'prepare':
        require(args.initial_plan and args.extra_plan, 'Original production plans required')
        prepare(args)
    else:
        require(args.after, 'Actual readback required')
        verify(args)


if __name__ == '__main__':
    main()
