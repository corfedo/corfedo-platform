#!/usr/bin/env python3
"""Check that test sources do not depend on the user or umask the tests run under.

Root ignores file permissions, so a test that removes a permission to provoke a failure fails as root, and one that relies on a
read-only directory to prove nothing was written proves nothing. Tests inject such failures at a seam instead, and never skip
themselves. Only ContainerWorkspace sets file modes: it shares files with containers, which run as other users than the test.
"""
from pathlib import Path
import re

ROOT = Path(__file__).resolve().parents[2]
COMMENTS = re.compile(r'//[^\n]*|/\*.*?\*/', re.S)
# What a test may not use, by name; strings are kept, so a process started as "chmod" counts too.
BANNED = {
    'file modes': re.compile(r'\bSetUnixFileMode\b'),
    'file attributes': re.compile(r'\bSetAttributes\b|\bIsReadOnly\s*=(?!=)'),
    'chmod or chown': re.compile(r'\bch(?:mod|own)\b'),
    'the process user': re.compile(r'\bget(?:e?uid|e?gid)\b'),
    'skipped tests': re.compile(r'\[\s*(?:Fact|Theory)\b[^\]]*\bSkip\w*\s*=|\bAssert\s*\.\s*Skip\w*\s*\(|\bSkipException\b'),
}
# The files that may, with what each uses; each must still use it.
ALLOWED = {
    'tests/Corfedo.Testing/Containers/ContainerWorkspace.cs': {'file modes', 'the process user'},
}

errors = []
used = {path: set() for path in ALLOWED}
for path in sorted((ROOT / 'tests').rglob('*.cs')):
    if {'obj', 'bin'} & set(path.parts):
        continue
    relative = path.relative_to(ROOT).as_posix()
    # Comments are blanked line for line, so reported lines match the file.
    code = COMMENTS.sub(lambda comment: '\n' * comment.group().count('\n'), path.read_text())
    for name, pattern in BANNED.items():
        if not pattern.search(code):
            continue
        if name in ALLOWED.get(relative, set()):
            used[relative].add(name)
        else:
            line = code.count('\n', 0, pattern.search(code).start()) + 1
            errors.append(f'{relative}:{line}: tests do not use {name}; inject the failure at a seam (docs/development/tests.md)')
for relative, names in ALLOWED.items():
    for name in sorted(names - used[relative]):
        errors.append(f'{relative}: allowed to use {name} but no longer does')

if errors:
    raise SystemExit('\n'.join(errors))
print('Test sources do not depend on the user or umask they run under.')
