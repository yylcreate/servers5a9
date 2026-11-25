import hashlib, json, pathlib, struct, sys, zlib

SIGNATURE = bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')

def string_at(data, cursor):
    size = 0
    shift = 0
    while True:
        value = data[cursor]
        cursor += 1
        size |= (value & 127) << shift
        if value < 128:
            break
        shift += 7
    return data[cursor:cursor + size].decode('utf-8'), cursor + size

def encode_string(text):
    data = text.encode('utf-8')
    n = len(data)
    prefix = bytearray()
    while n >= 128:
        prefix.append((n & 127) | 128)
        n >>= 7
    prefix.append(n)
    return bytes(prefix) + data

def parse(data):
    signature = data.find(SIGNATURE)
    assert signature > 8 and data.find(SIGNATURE, signature + 1) == -1
    manifest = struct.unpack_from('<q', data, signature - 8)[0]
    major, minor, count = struct.unpack_from('<III', data, manifest)
    assert major == 6, (major, minor)
    bundle_id, cursor = string_at(data, manifest + 12)
    fixed = data[cursor:cursor + 40]
    cursor += 40
    entries = []
    for _ in range(count):
        offset, size, compressed, kind = struct.unpack_from('<qqqB', data, cursor)
        path, cursor = string_at(data, cursor + 25)
        entries.append(dict(offset=offset, size=size, compressed=compressed, kind=kind, path=path))
    return signature, manifest, major, minor, bundle_id, fixed, entries

def extract(data, entry):
    raw = data[entry['offset']:entry['offset'] + (entry['compressed'] or entry['size'])]
    result = zlib.decompress(raw, -15) if entry['compressed'] else raw
    assert len(result) == entry['size']
    return result

if __name__ == '__main__':
    original, replacement, output = map(pathlib.Path, sys.argv[1:4])
    data = bytearray(original.read_bytes())
    if hashlib.sha256(data).hexdigest() != '02cc02344526fce796611b86ac79c489179b1b9c28f87b501f6cca59f7a9f0dc':
        raise ValueError('Unsupported pvfUtility.exe baseline')
    signature, old_manifest, major, minor, bundle_id, fixed, entries = parse(data)
    replacement_data = replacement.read_bytes()
    compressor = zlib.compressobj(level=9, wbits=-15)
    replacement_compressed = compressor.compress(replacement_data) + compressor.flush()
    target = next(e for e in entries if e['path'] == 'PvfCode.Services.dll')
    target.update(offset=len(data), size=len(replacement_data), compressed=len(replacement_compressed))
    data.extend(replacement_compressed)
    new_manifest = len(data)
    new_id = '95JP-compat-' + hashlib.sha256(replacement_data).hexdigest()[:24]
    data.extend(struct.pack('<III', major, minor, len(entries)) + encode_string(new_id) + fixed)
    for e in entries:
        data.extend(struct.pack('<qqqB', e['offset'], e['size'], e['compressed'], e['kind']) + encode_string(e['path']))
    struct.pack_into('<q', data, signature - 8, new_manifest)
    original_data = original.read_bytes()
    original_entries = {e['path']: e for e in parse(original_data)[-1]}
    unchanged = 0
    for e in parse(data)[-1]:
        if e['path'] == 'PvfCode.Services.dll':
            assert extract(data, e) == replacement_data
        else:
            assert extract(data, e) == extract(original_data, original_entries[e['path']]), e['path']
            unchanged += 1
    assert not output.exists()
    output.write_bytes(data)
    receipt = dict(input=str(original), output=str(output), input_sha256=hashlib.sha256(original_data).hexdigest(), output_sha256=hashlib.sha256(data).hexdigest(), changed=['PvfCode.Services.dll'], unchanged_entries=unchanged, original_bundle_id=bundle_id, patched_bundle_id=new_id, length=len(data))
    output.with_suffix('.receipt.json').write_text(json.dumps(receipt, indent=2), encoding='utf-8')
    print(json.dumps(receipt, indent=2))
