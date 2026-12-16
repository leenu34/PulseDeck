"""Hosted review only. Never transfer raw linker inputs or artifacts."""
import hashlib
import json
import os
from pathlib import Path
import re

def digest(p):
    with p.open('rb') as f:
        return hashlib.file_digest(f, 'sha256').hexdigest()

def bounded(p):
    if not p.is_file() or p.stat().st_size > 64 * 1024 * 1024:
        raise SystemExit('Missing or oversized evidence packet')
    data = p.read_bytes()
    if data.startswith((b'\xff\xfe', b'\xfe\xff')):
        return data.decode('utf-16')
    return data.decode('utf-8-sig', errors='replace')

def main():
    tmp=Path(os.environ['RUNNER_TEMP'])
    mp, rsp=(tmp/f'pulsedeck-link-review.{x}' for x in ('map','rsp'))
    maps=bounded(mp)
    response=bounded(rsp)
    exe=Path('engine-ci-output/locked-candidate/PulseDeck-IntifaceEngine.exe')
    descriptor=json.loads((exe.parent/'candidate.json').read_text(encoding='utf-8-sig'))
    if digest(exe) != descriptor['sha256'].lower() or exe.stat().st_size != descriptor['bytes']:
        raise SystemExit('Evidence did not match the candidate executable')
    names=('libcmt','libvcruntime','libucrt')
    entries=[]
    for name in names:
        refs=set()
        for match in re.finditer(r'(?im)"([^"\r\n]+\.lib)"|(?:^|\s)([^"\s\r\n]+\.lib)(?=\s|$)', response):
            path=match.group(1) or match.group(2)
            if path.lower().replace('/','\\').rsplit('\\',1)[-1] == name+'.lib':
                refs.add(path)
        # MAP symbol rows cite archive:member; input presence alone isn't proof of inclusion.
        members={m.group(1).lower() for m in re.finditer(
            r'(?im)(?:^|[\s\\])'+name+r'(?:\.lib)?:([\w.$@+\-]+\.obj)(?![\w.])',maps)}
        row=dict(archive=name+'.lib', referencedPathCount=len(refs), mapMemberCount=len(members),
                 status='unresolved')
        if len(refs)==1:
            raw=next(iter(refs))
            normalized=raw.replace('/','\\').lower()
            match=re.search(r'\\vc\\tools\\msvc\\([0-9.]+)\\lib\\x64\\',normalized)
            ucrt=re.search(r'\\windows kits\\10\\lib\\([0-9.]+)\\ucrt\\x64\\',normalized)
            file=Path(raw)
            if file.is_absolute() and file.is_file() and (match or ucrt):
                row.update(origin='vs-msvc' if match else 'sdk-ucrt', toolsetVersion=(match or ucrt)[1],
                           archiveSha256=digest(file),status='linked-members-observed' if members else 'input-only')
        entries.append(row)
    src=descriptor['source']
    s=dict(schema=1,notARelease=True,redistributionApproved=False,
           runId=int(os.environ['GITHUB_RUN_ID']),commit=os.environ['GITHUB_SHA'],
           engineSha256=descriptor['sha256'],engineBytes=descriptor['bytes'],
           upstream=src['upstream'],patchSha256=src['patchSha256'],lockSha256=src['lockSha256'],
           rustCommit=src['rustCommit'],target=src['target'],mapSha256=digest(mp),responseSha256=digest(rsp),
           libraries=entries, priorEngineHashMatched=descriptor['sha256'].lower() ==
               '7e20562c6892c8313b0abdf3174154d61a0380fae14704f66dbf9d3be22cbd99')
    Path('engine-ci-output/link-summary.json').write_text(json.dumps(s,indent=2)+'\n',encoding='utf-8')

if __name__ == '__main__':
    main()
