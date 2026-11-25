"""将已核实的非武器附加蓝字原 token 绑定为现有 PVF 应用器的前值差量。"""
import argparse
import collections
import hashlib
import json
from pathlib import Path
import struct


ALIASES = {'add physical critical hit', 'add magical critical hit', 'add stuck', 'add stuck resistance'}
EXCLUDED_FIELDS = {'move speed', 'inventory limit', 'physical attack', 'magical attack',
                   'physical defense', 'magical defense', 'equipment physical attack',
                   'equipment magical attack', 'equipment physical defense', 'equipment magical defense',
                   'separate attack', 'attack speed', 'cast speed',
                   'physical critical hit', 'magical critical hit', 'stuck'}
BOOK_CARD = 490018002
CONTROL_LENGTHS = {'poison': 7, 'lightning': 7, 'bleeding': 7, 'hold': 6, 'burn': 9}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def label(token):
    return (token.get('str') or {}).get('text')


def value(token):
    if token['str'] is not None:
        return token['str']['text']
    if token['type'] in (2, 4):
        return dict(raw=token['value'], float32=struct.unpack('<f', struct.pack('<i', token['value']))[0],
                    type=token['type'])
    return token['value']


def sections(doc):
    # 沿用已验证的导出分段算法；本工具不解析、写入或重建 PVF。
    tokens = doc['tokens']
    closes = {label(token)[2:-1].lower() for token in tokens
              if token['type'] == 3 and label(token).startswith('[/')}
    stack, result = [], []
    for index, token in enumerate(tokens):
        if token['type'] != 3:
            continue
        name = label(token)[1:-1].lower()
        if name.startswith('/'):
            if name[1:] in stack:
                while stack and stack.pop() != name[1:]:
                    pass
            continue
        end = index + 1
        while end < len(tokens) and tokens[end]['type'] != 3:
            end += 1
        result.append(dict(index=index, label=name, parent=stack.copy(),
                           values=[value(row) for row in tokens[index + 1:end]], block=name in closes))
        if name in closes:
            stack.append(name)
    return result


def export(folder, path):
    require('\\' not in path and not path.startswith('/') and '..' not in path.split('/'),
            f'Invalid resource path: {path}')
    doc = load(folder / (path.replace('/', '_') + '.json'))
    require(doc['path'] == path, f'Export path mismatch: {path}')
    raw = b''.join(struct.pack('<BI', token['type'], token['value'] & 0xffffffff) for token in doc['tokens'])
    require(len(raw) == doc['bytes'] and hashlib.sha256(raw).hexdigest() == doc['sha256'],
            f'Export token/before digest mismatch: {path}')
    return doc


def same(left, right):
    return (left == right or len(left) == 1 and right == [left[0], left[0]] or
            len(right) == 1 and left == [right[0], right[0]])


def pve(fields):
    table, = [field['index'] for field in fields if field['label'] == 'enchant table']
    pvp = [field['index'] for field in fields if field['label'] == 'pvp' and
           field['parent'] == ['enchant table', 'enchant index']]
    require(len(pvp) <= 1, 'Multiple PVP boundaries')
    close = pvp[0] if pvp else 1 << 30
    return [field for field in fields if field['parent'] == ['enchant table', 'enchant index'] and
            table < field['index'] < close and field['label'] != 'pvp']


def save(path, data):
    path.write_text(json.dumps(data, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')


def build(classification_path, source_exports, current_exports, card_paths, output, include_status_control=False):
    classification, paths = load(classification_path), load(card_paths)
    source_pools = load(source_exports / 'string-pools.json')
    pools = load(current_exports / 'string-pools.json')
    for key in ('ansiSha256', 'wideSha256', 'ansiBytes', 'wideBytes'):
        require(source_pools[key] == pools[key], f'Source/current string pool mismatch: {key}')
    for key in ('ansiSha256', 'wideSha256'):
        require(len(pools[key]) == 64 and all(c in '0123456789abcdef' for c in pools[key]),
                f'Invalid string pool digest: {key}')

    by_card = collections.defaultdict(list)
    seen = set()
    for field in classification['confirmedResourceGaps']:
        card, name = field['card'], field['label']
        require(card != BOOK_CARD and '/weapon/' not in field['source'] and
                field['source'].startswith('equipment/character/common/'),
                f'Excluded source scope: {card}')
        require(name not in EXCLUDED_FIELDS and field.get('category') == '明确附加蓝字',
                f'Unconfirmed or intrinsic field: {card}:{name}')
        require((card, name) not in seen, f'Duplicate classified field: {card}:{name}')
        seen.add((card, name))
        by_card[card].append(field)

    entries, metadata, skipped, issues = [], [], [], []
    for card, gaps in sorted(by_card.items()):
        orb_id = gaps[0]['orb']
        require(all(gap['source'] == gaps[0]['source'] and gap['orb'] == orb_id for gap in gaps),
                f'Inconsistent classified source/orb: {card}')
        source = export(source_exports, gaps[0]['source'])
        carddoc = export(current_exports, paths[str(card)])
        orb = export(current_exports, paths[str(orb_id)])
        sf, cf = sections(source), sections(carddoc)
        pf, tokens, fields = pve(cf), [], []
        require(not any(label(token) == '[enchant table]' for token in orb['tokens']),
                f'Orb must reference its card instead of owning an enchant table: {orb_id}')
        link, = [i for i, token in enumerate(orb['tokens']) if label(token) == '[monster card id]']
        require(link + 1 < len(orb['tokens']) and orb['tokens'][link + 1]['type'] == 0 and
                orb['tokens'][link + 1]['value'] == card, f'Orb/card reference mismatch: {orb_id}')
        for gap in gaps:
            name = gap['label']
            field, = [row for row in sf if not row['parent'] and row['label'] == name]
            require(field['values'] == gap['values'], f'Source value changed: {card}:{name}')
            alias = name.removeprefix('add ') if name in ALIASES else None
            existing = [row for row in pf if row['label'] in (name, alias)]
            if any(not same(row['values'], gap['values']) for row in existing):
                issues.append(dict(card=card, label=name, reason='same label/native alias different current value',
                                   existing=existing, wanted=gap['values']))
                continue
            if existing:
                skipped.append(dict(card=card, label=name, reason='current same-label/native alias candidate exists',
                                    matches=existing))
                continue
            index, end = field['index'], field['index'] + 1
            while end < len(source['tokens']) and source['tokens'][end]['type'] != 3:
                end += 1
            exact = source['tokens'][index:end]
            require(label(exact[0]).lower() == '[' + name + ']' and
                    all(token['type'] in (0, 2, 4) for token in exact[1:]),
                    f'Non-static source field: {card}:{name}')
            tokens.extend(dict(Type=token['type'], Value=token['value']) for token in exact)
            fields.append(dict(label=name, values=gap['values'], sourceTokenIndex=index,
                               rawTypes=[token['type'] for token in exact[1:]]))
        blocks = []
        if include_status_control:
            controls = [row for row in sf if not row['parent'] and row['label'] == 'active status control info']
            require(len(controls) <= 1, f'Multiple source status-control blocks: {card}')
            for control in controls:
                start = control['index']
                end = next(index for index, token in enumerate(source['tokens']) if index > start and
                           label(token) == '[/active status control info]')
                exact = source['tokens'][start:end + 1]
                require(exact[1]['type'] == 6 and CONTROL_LENGTHS.get(label(exact[1])) == len(exact) and
                        all(token['type'] == 0 for token in exact[2:-1]),
                        f'Unsupported status-control shape: {card}')
                current = [row for row in pf if row['label'] == 'active status control info']
                if current:
                    require(len(current) == 1, f'Multiple card status-control blocks: {card}')
                    old_start = current[0]['index']
                    old_end = next(index for index, token in enumerate(carddoc['tokens']) if index > old_start and
                                   label(token) == '[/active status control info]')
                    old = carddoc['tokens'][old_start:old_end + 1]
                    require([(token['type'], token['value']) for token in old] ==
                            [(token['type'], token['value']) for token in exact],
                            f'Existing card status-control conflict: {card}')
                    continue
                tokens.extend(dict(Type=token['type'], Value=token['value']) for token in exact)
                blocks.append(dict(label='active status control info', sourceTokenIndex=start, tokens=len(exact)))
        boundaries = [row for row in cf if row['label'] == 'pvp' and
                      row['parent'] == ['enchant table', 'enchant index']]
        if boundaries:
            insertion = boundaries[0]['index']
        else:
            insertion, = [i for i, token in enumerate(carddoc['tokens']) if label(token) == '[/enchant index]']
        if tokens:
            entries.append(dict(Path=carddoc['path'], BeforeSha256=carddoc['sha256'],
                                Reason='补齐非武器宝珠来源原生PVE附加静态属性',
                                Edits=[dict(Index=insertion, DeleteCount=0, Tokens=tokens)]))
        metadata.append(dict(card=card, orb=orb_id, name=gaps[0]['name'], source=source['path'],
                             sourceSha256=source['sha256'], cardPath=carddoc['path'],
                             cardSha256=carddoc['sha256'], orbPath=orb['path'], orbSha256=orb['sha256'],
                             fields=fields, existingPveScalars=pf, rawCardPvpLegacyAndOrbUnchanged=True,
                             **(dict(blocks=blocks) if include_status_control else {})))
    require(not issues, f'Existing PVE value conflict: {issues}')
    plan = dict(SourceAnsiSha256=pools['ansiSha256'], SourceWideSha256=pools['wideSha256'],
                RequiredPaths=[path for row in metadata for path in (row['source'], row['cardPath'], row['orbPath'])],
                Entries=entries)
    summary = dict(cards=len(entries), orbsLinked=len(metadata), sourceFields=sum(len(row['fields']) for row in metadata),
                   insertTokens=sum(len(row['Edits'][0]['Tokens']) for row in entries), skipped=skipped, issues=issues,
                   labels=dict(collections.Counter(field['label'] for row in metadata for field in row['fields'])),
                   noPvfWrites=True)
    if include_status_control:
        summary['statusControlBlocks'] = sum(len(row['blocks']) for row in metadata)
        summary['statusControlTokens'] = sum(block['tokens'] for row in metadata for block in row['blocks'])
    save(output, plan)
    save(output.with_suffix('.metadata.json'), metadata)
    save(output.with_suffix('.summary.json'), summary)
    print(json.dumps(summary, ensure_ascii=True))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--classification', type=Path, required=True)
    parser.add_argument('--source-exports', type=Path, required=True)
    parser.add_argument('--current-exports', type=Path, required=True)
    parser.add_argument('--card-paths', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--include-status-control', action='store_true',
                        help='为已分类的来源卡补原生异常控制块，遇已有不同值拒绝')
    args = parser.parse_args()
    build(args.classification, args.source_exports, args.current_exports, args.card_paths, args.output, args.include_status_control)
