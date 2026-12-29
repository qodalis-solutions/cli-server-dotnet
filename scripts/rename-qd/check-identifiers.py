#!/usr/bin/env python3
"""Maps every public identifier of 3.0.0 through the rename rules and compares with the 3.1.0 export.

Fails (exit 1) on a name that is missing in 3.1.0 and not listed in removed-identifiers.txt, on a 3.1.0 name no 3.0.0
name maps to (unmapped), and on a rename inside a longer word (`Client`, `Clip`, ...): the rule only matches `Cli` as a
whole PascalCase/camelCase word part. The kept command-model names are listed in kept-identifiers.txt.
usage: python3 scripts/rename-qd/check-identifiers.py
"""
import os, re, sys
here = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, here)
import importlib.util
spec = importlib.util.spec_from_file_location('rename', os.path.join(here, 'rename.py'))
# rename.py chdirs to the repository root on import: harmless here
rename = importlib.util.module_from_spec(spec); spec.loader.exec_module(rename)

def read(name):
    return [l.rstrip('\n') for l in open(os.path.join(here, name), encoding='utf-8') if l.strip() and not l.startswith('#')]

old, new = read('identifiers-3.0.0.txt'), set(read('identifiers-3.1.0.txt'))
removed = set(read('removed-identifiers.txt'))
added = set(read('added-identifiers.txt'))
kept = set(read('kept-identifiers.txt'))

def map_name(line):
    kind, rest = line.split(' ', 1)
    out = rename.names(rest)
    out = rename.words(out)
    parts = out.replace('::', '.').split('.')
    mapped = []
    for p in parts:
        mapped.append(rename.ident(p))
    # re-join the member separator
    if '::' in rest:
        ns_type, member = rest.rsplit('::', 1)
        t = rename.words(rename.names(ns_type))
        t = '.'.join(rename.ident(x) for x in t.split('.'))
        return f'{kind} {t}::{rename.ident(rename.words(member))}'
    return f'{kind} ' + '.'.join(mapped)

bad = []
expected = set()
for line in old:
    m = map_name(line)
    if line in removed or m in removed:
        continue
    expected.add(m)
    if m not in new:
        bad.append(f'missing in 3.1.0: {line} -> {m}')
for n in sorted(new - expected - added):
    bad.append(f'unmapped in 3.1.0: {n}')
# a rename inside a longer word (Client, Clip, ...): the count of such `Cli` stays the same through the rules
for line in old:
    for tok in re.findall(r'[A-Za-z_][A-Za-z0-9_]*', line):
        n = len(re.findall(r'Cli(?=[a-z])', tok))
        if n and len(re.findall(r'Cli(?=[a-z])', rename.ident(rename.words(tok)))) != n:
            bad.append(f'renamed inside a word: {tok}')
print(f'{len(old)} names in 3.0.0, {len(new)} in 3.1.0, {len(removed)} removed on purpose, {len(kept)} kept command-model names')
for b in bad[:80]: print(b)
print('FAIL' if bad else 'OK', len(bad))
sys.exit(1 if bad else 0)
