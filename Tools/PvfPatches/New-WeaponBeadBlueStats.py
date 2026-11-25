"""Build a precondition-bound delta from exported weapon/card/orb definitions."""
import argparse
import json
from pathlib import Path


STATIC_FIELDS = {
    490015001: {'add equipment physical attack': [44, 44], 'add equipment magical attack': [44, 44], 'add separate attack': [44, 44]},
    490015003: {'add physical attack': [25]},
    490015008: {'all elemental attack': [30], 'dark resistance': [20]},
    490015010: {'add attack speed': [150], 'add cast speed': [150], 'add move speed': [100], 'stuck resistance': [30], 'equipment physical defense': [960, 960]},
    490015011: {'add move speed': [120]},
    490015012: {'add cast speed': [100]},
    490015021: {'add magical attack': [100], 'add physical defense': [100], 'add magical defense': [100], 'equipment physical defense': [960, 960], 'equipment magical defense': [960, 960], 'all elemental attack': [30]},
    490015022: {'add attack speed': [100], 'add cast speed': [150], 'all elemental attack': [22]},
    490015023: {'all elemental attack': [25], 'all elemental resistance': [15]},
    490015027: {'add attack speed': [50], 'add move speed': [50]},
    490015028: {'all elemental attack': [20]},
    490015030: {'all elemental attack': [22], 'all elemental resistance': [15]},
    490015033: {'all elemental resistance': [30]},
}
SKILL_CARDS = {490015009, 490015011, 490015012, 490015015, 490015016,
               490015017, 490015020, 490015021, 490015023, 490015025,
               490015026, 490015027, 490015029, 490015031, 490015034}
JOB_NAMES = {
    '[fighter]': '格斗家（女）', '[at fighter]': '格斗家（男）',
    '[gunner]': '神枪手（男）', '[at gunner]': '神枪手（女）',
    '[mage]': '魔法师（女）', '[at mage]': '魔法师（男）',
    '[priest]': '圣职者（男）', '[at priest]': '圣职者（女）',
    '[thief]': '暗夜使者', '[demonic lancer]': '魔枪士', '[gun blader]': '枪剑士',
}


def load(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def text(token):
    return token['str']['text'] if token['str'] else None


def build(audit, dump, output):
    rows = load(audit / 'full-field-data.json')
    paths = load(audit / 'stackable-paths.json')
    pools = load(dump / 'string-pools.json')
    names = {(s['job'], s['skill']): s['name'] for s in load(audit / 'skill-names.json')}
    entries, required, skills, statics = {}, set(), [], []

    def document(path):
        required.add(path)
        return load(dump / (path.replace('/', '_') + '.json'))

    def entry(doc):
        return entries.setdefault(doc['path'], dict(Path=doc['path'], BeforeSha256=doc['sha256'],
            Reason='补齐武器宝珠PVE附加属性及真实技能源的详情显示', Edits=[]))

    for row in rows:
        card = row['card']
        if card not in STATIC_FIELDS and card not in SKILL_CARDS and card != 490015004:
            continue
        source, doc, orb = document(row['path']), document(paths[str(card)]), document(paths[str(row['orb'])])
        link, = [i for i, t in enumerate(orb['tokens']) if text(t) == '[monster card id]']
        assert orb['tokens'][link + 1]['value'] == card
        if card in STATIC_FIELDS:
            added = []
            for name, expected in STATIC_FIELDS[card].items():
                field, = [f for f in row['sourceFields'] if not f['parent'] and f['label'] == name]
                assert field['values'] == expected, (card, name)
                start = field['index']
                tokens = source['tokens'][start:start + 1 + len(expected)]
                assert text(tokens[0]) == '[' + name + ']' and [t['value'] for t in tokens[1:]] == expected
                assert all(t['type'] == 0 for t in tokens[1:])
                assert not any(f['label'] == name and f['parent'] == ['enchant table', 'enchant index'] for f in row['cardFields'])
                added.extend(dict(Type=t['type'], Value=t['value']) for t in tokens)
                statics.append(dict(card=card, field=name, values=expected))
            pvp, = [f for f in row['cardFields'] if f['label'] == 'pvp' and f['parent'] == ['enchant table', 'enchant index']]
            assert text(doc['tokens'][pvp['index']]) == '[pvp]'
            entry(doc)['Edits'].append(dict(Index=pvp['index'], DeleteCount=0, Tokens=added))
        display = []
        if card == 490015004:
            tokens = [text(t) if t['str'] else str(t['value']) for t in source['tokens']]
            tokens = tokens[tokens.index('[all skill item container]'):tokens.index('[/all skill item container]') + 1]
            lower, upper, bonus = [int(tokens[tokens.index(k) + 1]) for k in ('[lower bound level]', '[upper bound level]', '[value]')]
            assert (lower, upper, bonus) == (1, 85, 2) and '[except for ex skill]' in tokens
            display.append('所有职业 Lv1～85 技能等级 +2（特性技能除外）')
        if card in SKILL_CARDS:
            field, = [f for f in row['sourceFields'] if not f['parent'] and f['label'] == 'skill levelup']
            values = field['values']
            assert len(values) % 3 == 0
            for i in range(0, len(values), 3):
                job, skill, bonus = values[i:i + 3]
                name = names[(job, skill)]
                display.append(f'{JOB_NAMES[job]} [{name}] 技能等级 +{bonus}')
                skills.append(dict(card=card, job=job, skill=skill, name=name, bonus=bonus))
        if display:
            for target in (doc, orb):
                pos, = [i + 1 for i, t in enumerate(target['tokens']) if text(t) == '[stat desc]']
                previous = text(target['tokens'][pos])
                assert previous is not None and not any(line in previous for line in display)
                updated = '\n'.join(display) + '\n\n' + previous
                entry(target)['Edits'].append(dict(Index=pos, DeleteCount=1,
                    Tokens=[dict(Type=target['tokens'][pos]['type'], Value=0, NewWideText=updated)]))
    assert len(skills) == 35 and len(statics) == 30
    plan = dict(SourceAnsiSha256=pools['ansiSha256'], SourceWideSha256=pools['wideSha256'],
                RequiredPaths=sorted(required), Entries=sorted(entries.values(), key=lambda e: e['Path']))
    output.write_text(json.dumps(plan, ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    output.with_suffix('.coverage.json').write_text(json.dumps(dict(skills=skills, statics=statics,
        rangeSkills=[dict(card=490015004, lower=1, upper=85, bonus=2, excludeEx=True)]), ensure_ascii=False, indent=2) + '\n', encoding='utf-8')
    print(json.dumps(dict(entries=len(entries), skillTriplets=len(skills), staticFields=len(statics))))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--audit-dir', type=Path, required=True)
    parser.add_argument('--dump-dir', type=Path, required=True)
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    build(args.audit_dir, args.dump_dir, args.output)
