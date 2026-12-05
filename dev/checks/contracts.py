#!/usr/bin/env python3
"""Fail on contract changes that break the release this one runs beside in a rolling update.

CorfedoRunsBeside in Directory.Build.props declares the releases this one runs beside; the newest is the baseline, whose snapshot
contracts/previous-release.txt holds below a `release <version>` line. Compares contracts/snapshot.txt with it under the
rolling-update rules this module implements, prints each finding and exits 1 when there is one. With no release declared there is
nothing to compare and contracts/previous-release.txt must not exist. With --host it first fails unless that built Corfedo.Host
writes contracts/snapshot.txt as committed.
"""
import argparse
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
PREVIOUS = 'contracts/previous-release.txt'
MIGRATIONS = 'src/Corfedo.Data/Migrations/'


def version(release):
    return tuple(int(part) for part in release.split('.'))


def baseline(props):
    """The newest release CorfedoRunsBeside declares in the text of Directory.Build.props, or None when the list is empty."""
    declared = ET.fromstring(props).findtext('.//CorfedoRunsBeside') or ''
    return max((release.strip() for release in declared.split(';') if release.strip()), key=version, default=None)


def verify_release(root, revision):
    """Fail unless the checkout at root, of the commit revision, holds the snapshot of the release it declares.

    The declared baseline must be the newest release tag lower than Version in Directory.Build.props, wherever the tag is in the
    history, so a patch release has the previous patch of its line as baseline even when a newer minor release exists. Prerelease tags
    are not releases; a prerelease Version is compared by its major.minor.patch. contracts/previous-release.txt must hold the baseline
    tag's snapshot, and the migrations of that tag must be unchanged at the revision: only the model snapshot changes and migrations
    are added. With no release declared the file must not exist.
    """
    def git(*command):
        return subprocess.check_output(['git', *command], cwd=root)
    props = (root / 'Directory.Build.props').read_text()
    release, previous = baseline(props), root / PREVIOUS
    if release is None:
        if previous.exists():
            raise SystemExit(f'CorfedoRunsBeside declares no release, but {PREVIOUS} exists. Run ./dev/run contracts:release.')
        return
    own = re.split(r'[-+]', ET.fromstring(props).findtext('.//Version') or '', maxsplit=1)[0]
    if not re.fullmatch(r'\d+\.\d+\.\d+', own):
        raise SystemExit(f'Version in Directory.Build.props is not major.minor.patch: {own!r}.')
    tags = [tag[1:] for tag in git('tag', '--list', 'v*').decode().split() if re.fullmatch(r'v\d+\.\d+\.\d+', tag)]
    newest = max((tag for tag in tags if version(tag) < version(own)), key=version, default=None)
    if newest != release:
        found = f'the newest release tag lower than Version {own} is {newest}' if newest else f'no release tag is lower than Version {own}'
        raise SystemExit(f'CorfedoRunsBeside declares {release} as its newest release, but {found}.')
    if not previous.exists() or previous.read_bytes() != f'release {release}\n'.encode() + git('show', f'refs/tags/v{release}:contracts/snapshot.txt'):
        raise SystemExit(f'{PREVIOUS} is not the snapshot of release {release}. Run ./dev/run contracts:release.')
    def migrations(commit):
        return {path: blob for blob, path in (line.split(' ')[2].split('\t', 1) for line in git('ls-tree', '-r', commit, '--', MIGRATIONS).decode().splitlines())}
    released, current = migrations(f'refs/tags/v{release}'), migrations(revision)
    changed = sorted(path for path, blob in released.items() if not path.endswith('/CorfedoDbContextModelSnapshot.cs') and current.get(path) != blob)
    if changed:
        raise SystemExit(f'Migrations of release {release} are changed or deleted: {", ".join(changed)}. A released migration stays as released.')


def parse(text):
    """The version of an optional first `release <version>` line, and the sections of headed blocks:
    {section: {header key: (header fields, [member lines])}} plus flat sections. A header key appears once per section."""
    lines = text.splitlines()
    release = lines.pop(0).split(' ', 1)[1] if lines and lines[0].startswith('release ') else None
    sections, name, section, block = {}, None, None, None
    for line in lines:
        if line.startswith('[') and line.endswith(']'):
            name = line[1:-1]
            section = sections.setdefault(name, {})
            block = None
        elif section is None:
            raise ValueError(f'Line before the first section: {line}')
        elif not line.startswith(' '):
            fields = line.split(' ')
            if fields[0] in ('operation', 'initialized') or '=' in fields[0]:
                section[line] = (fields, [])
                block = None
            else:
                key = ' '.join(fields[:2])
                if key in section:
                    raise ValueError(f'Block {key} appears twice in [{name}]')
                block = section[key] = (fields, [])
        elif block is not None:
            block[1].append(line)
    return release, sections


def nullable(type_name):
    return type_name.endswith('?')


def members(lines):
    """Keys by index (MessagePack) or properties by name (JSON), each with type and required flag; the discriminator property of a
    polymorphic type; union cases; enum values.

    Members of a nested JSON object are indented below it and named by their path from the document root.
    """
    result, path = {}, []
    for line in lines:
        del path[(len(line) - len(line.lstrip(' '))) // 2 - 1:]
        line = line.strip()
        fields = line.split(' ')
        if fields[0] == 'key':
            result['key ' + fields[1]] = (fields[2], fields[3], 'required' in fields[4:])
        elif fields[0] in ('property', 'object'):
            name = '.'.join(path + [fields[1]])
            result[fields[0] + ' ' + name] = (name, fields[2], 'required' in fields[3:])
            if fields[0] == 'object':
                path.append(fields[1])
        elif fields[0] == 'discriminator':
            result['discriminator'] = (fields[1], fields[1], False)
        elif fields[0] == 'union':
            result['union ' + fields[1]] = (fields[2], fields[2], False)
        else:
            name, _, value = line.partition('=')
            result['value ' + name] = (name, value, False)
    return result


def compare_members(where, before, after, initialized, findings, json, strict=False):
    """Strict members belong to a document whose readers reject unknown members, so any added or removed member breaks one side."""
    old, new = members(before), members(after)
    for key, (name, type_name, required) in new.items():
        if key not in old:
            if key.startswith('value ') or key.startswith('union '):
                findings.append(f'{where}: {key} added; an older receiver reads an unknown value')
            elif key == 'discriminator':
                findings.append(f'{where}: discriminator {name} added; an older receiver reads the type without it')
            elif strict:
                findings.append(f'{where}: {key} added; the previous release\'s reader rejects unknown members')
            elif json and required:
                findings.append(f'{where}: {key} added as required; an older sender omits it')
            elif not json and (required or not nullable(type_name)):
                findings.append(f'{where}: {key} {name} added without a nullable type; absence reads as a value')
            elif not json and initialized(key.split(' ')[1]):
                findings.append(f'{where}: {key} {name} added with an initializer; a receiver ignores it for an absent key')
            continue
        old_name, old_type, old_required = old[key]
        if key == 'discriminator' and old_name != name:
            findings.append(f'{where}: discriminator changed from {old_name} to {name}')
        elif key.startswith('value ') and old_type != type_name:
            findings.append(f'{where}: {key} changed from {old_type} to {type_name}')
        elif key.startswith('key ') and old_name != name:
            findings.append(f'{where}: {key} reused by {name} (was {old_name}); retired indexes are never reused')
        elif old_type.rstrip('?') != type_name.rstrip('?'):
            findings.append(f'{where}: {key} changed type from {old_type} to {type_name}')
        elif nullable(old_type) and not nullable(type_name) or required and not old_required:
            findings.append(f'{where}: {key} became required or non-nullable')
    for key, (name, type_name, required) in old.items():
        if key in new:
            continue
        if key.startswith('value ') or key.startswith('union '):
            findings.append(f'{where}: {key} removed; the previous release still sends it')
        elif key == 'discriminator':
            findings.append(f'{where}: discriminator {name} removed; the previous release still sends it')
        elif strict:
            findings.append(f'{where}: {key} removed; this release\'s reader rejects it in what the previous release writes')
        elif required or not nullable(type_name):
            findings.append(f'{where}: {key} {name} removed without first being made nullable and unread for one release')


def job(fields):
    """Policy revision, policy digest and argument type of a `job` header."""
    return (fields + ['', ''])[2:5]


def compare(previous, current):
    """Findings for the snapshot text current against the snapshot text previous."""
    findings = []
    (_, before), (_, after) = parse(previous), parse(current)
    initialized = set(after.get('initializers', {}))

    old_operations, new_operations = before.get('operations', {}), after.get('operations', {})
    for header in old_operations:
        if header.startswith('operation ') and header not in new_operations:
            findings.append(f'{header}: removed or changed; callers of the previous release may still call it')
    for section in ('operations', 'messages', 'documents', 'strict-documents', 'jobs'):
        old, new = before.get(section, {}), after.get(section, {})
        for key, (fields, lines) in new.items():
            if key not in old or fields[0] in ('operation', 'initialized'):
                continue
            old_fields, old_lines = old[key]
            if fields[0] == 'job':
                (old_revision, old_digest, old_argument), (revision, digest, argument) = job(old_fields), job(fields)
                if int(revision) < int(old_revision):
                    findings.append(f'{key}: policy revision {revision} is lower than {old_revision} of the previous release')
                elif revision == old_revision and digest != old_digest:
                    findings.append(f'{key}: policy changed under revision {revision}; Corfedo Work refuses to start beside the previous release')
                if argument != old_argument:
                    findings.append(f'{key}: argument type changed from {old_argument} to {argument}')
            if fields[0] in ('message', 'document') and old_fields[2] != fields[2]:
                findings.append(f'{key}: changed type from {old_fields[2]} to {fields[2]}')
            type_name = fields[1] if fields[0] in ('type', 'abstract', 'enum') else fields[2]
            compare_members(key, old_lines, lines, lambda index: f'initialized {type_name} {index}' in initialized,
                            findings, section != 'operations', section == 'strict-documents')
        for key, (fields, _) in old.items():
            if key not in new and fields[0] in ('message', 'document', 'job'):
                findings.append(f'{key}: removed; its handler or reader stays for one release after the last writer')
    old_failures, new_failures = before.get('failures', {}), after.get('failures', {})
    findings += [f'failure {code}: removed or renumbered' for code in old_failures if code not in new_failures]
    old_kinds, new_kinds = before.get('change-kinds', {}), after.get('change-kinds', {})
    findings += [f'change kind {kind}: removed or renumbered; the previous release still publishes it' for kind in old_kinds if kind not in new_kinds]
    return findings


def verify_current(host, snapshot, root):
    """Fail unless the built Corfedo.Host.dll at host writes the snapshot text of the file snapshot."""
    (root / '.local').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='contracts-', dir=root / '.local') as temporary:
        generated = Path(temporary) / 'snapshot.txt'
        subprocess.run(['dotnet', str(host), 'describe-contracts', '--output', str(generated)], check=True)
        if generated.read_bytes() != snapshot.read_bytes():
            raise SystemExit('The contract snapshot is stale. Run ./dev/run contracts:generate and review the changes.')
    print('The contract snapshot matches the code.', flush=True)


def main(root=ROOT):
    parser = argparse.ArgumentParser()
    parser.add_argument('--current', type=Path, default=root / 'contracts/snapshot.txt')
    parser.add_argument('--previous', type=Path, help='compare with this snapshot instead of the release CorfedoRunsBeside declares')
    parser.add_argument('--host', type=Path, help='first fail unless this built Corfedo.Host.dll writes the --current snapshot')
    args = parser.parse_args()
    if args.host is not None:
        verify_current(args.host, args.current, root)
    if args.previous is None:
        release, args.previous = baseline((root / 'Directory.Build.props').read_text()), root / PREVIOUS
        if release is None:
            if args.previous.exists():
                raise SystemExit(f'CorfedoRunsBeside declares no release, but {PREVIOUS} exists. Run ./dev/run contracts:release.')
            print('CorfedoRunsBeside declares no release; nothing to compare.')
            return
        if not args.previous.exists() or parse(args.previous.read_text())[0] != release:
            raise SystemExit(f'{PREVIOUS} is not the snapshot of release {release}. Run ./dev/run contracts:release.')
    findings = compare(args.previous.read_text(), args.current.read_text())
    for finding in findings:
        print(finding)
    print(f'{len(findings)} contract change(s) incompatible with the previous release.')
    sys.exit(1 if findings else 0)


if __name__ == '__main__':
    main()
