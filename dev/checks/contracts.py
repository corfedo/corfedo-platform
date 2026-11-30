#!/usr/bin/env python3
"""Report contract changes since the previous release that break a release running beside it.

Compares contracts/snapshot.txt with contracts/previous-release.txt under the rolling-update rules this module implements
and prints each finding. Findings do not fail the check until the first public release.
"""
import argparse
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]


def parse(path):
    """Sections of headed blocks: {section: {header key: (header fields, [member lines])}} plus flat sections."""
    sections, section, block = {}, None, None
    for line in path.read_text().splitlines():
        if line.startswith('[') and line.endswith(']'):
            section = sections.setdefault(line[1:-1], {})
            block = None
        elif not line.startswith(' '):
            fields = line.split(' ')
            if fields[0] in ('operation', 'initialized') or '=' in fields[0]:
                section[line] = (fields, [])
                block = None
            else:
                block = section.setdefault(' '.join(fields[:2]), (fields, []))
        elif block is not None:
            block[1].append(line)
    return sections


def nullable(type_name):
    return type_name.endswith('?')


def members(lines):
    """Keys by index (MessagePack) or properties by name (JSON), each with type and required flag; union cases; enum values.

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
        elif fields[0] == 'union':
            result['union ' + fields[1]] = (fields[2], fields[2], False)
        else:
            name, _, value = line.partition('=')
            result['value ' + name] = (name, value, False)
    return result


def compare_members(where, before, after, initialized, findings, json):
    old, new = members(before), members(after)
    for key, (name, type_name, required) in new.items():
        if key not in old:
            if key.startswith('value ') or key.startswith('union '):
                findings.append(f'{where}: {key} added; an older receiver reads an unknown value')
            elif json and required:
                findings.append(f'{where}: {key} added as required; an older sender omits it')
            elif not json and (required or not nullable(type_name)):
                findings.append(f'{where}: {key} {name} added without a nullable type; absence reads as a value')
            elif not json and initialized(key.split(' ')[1]):
                findings.append(f'{where}: {key} {name} added with an initializer; a receiver ignores it for an absent key')
            continue
        old_name, old_type, old_required = old[key]
        if key.startswith('value ') and old_type != type_name:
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
        elif required or not nullable(type_name):
            findings.append(f'{where}: {key} {name} removed without first being made nullable and unread for one release')


def compare(previous, current):
    findings = []
    before, after = parse(previous), parse(current)
    initialized = set(after.get('initializers', {}))

    old_operations, new_operations = before.get('operations', {}), after.get('operations', {})
    for header in old_operations:
        if header.startswith('operation ') and header not in new_operations:
            findings.append(f'{header}: removed or changed; callers of the previous release may still call it')
    for section in ('operations', 'messages', 'documents', 'jobs'):
        old, new = before.get(section, {}), after.get(section, {})
        for key, (fields, lines) in new.items():
            if key not in old or fields[0] in ('operation', 'initialized'):
                continue
            old_fields, old_lines = old[key]
            if section == 'jobs':
                if fields[0] == 'job' and old_fields[2] == fields[2] and (old_fields[3] != fields[3] or old_lines != lines):
                    findings.append(f'{key}: arguments changed without a new ArgsVersion')
                elif fields[0] == 'job' and old_fields[2] not in (fields[5].split(',') if len(fields) > 5 else [fields[2]]):
                    findings.append(f'{key}: ArgsVersion {old_fields[2]} of the previous release is not read; keep an upgrade from it')
                elif fields[0] != 'job' and old_lines != lines:
                    findings.append(f'{key}: changed; jobs whose arguments reach it need a new ArgsVersion')
                continue
            if fields[0] in ('message', 'document') and old_fields[2] != fields[2]:
                findings.append(f'{key}: changed type from {old_fields[2]} to {fields[2]}')
            type_name = fields[1] if fields[0] in ('type', 'abstract', 'enum') else fields[2]
            compare_members(key, old_lines, lines, lambda index: f'initialized {type_name} {index}' in initialized,
                            findings, section != 'operations')
        for key, (fields, _) in old.items():
            if key not in new and fields[0] in ('message', 'document', 'job'):
                findings.append(f'{key}: removed; its handler or reader stays for one release after the last writer')
    old_failures, new_failures = before.get('failures', {}), after.get('failures', {})
    findings += [f'failure {code}: added; callers of the previous release do not know it' for code in new_failures if code not in old_failures]
    findings += [f'failure {code}: removed or renumbered' for code in old_failures if code not in new_failures]
    return findings


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--current', type=Path, default=ROOT / 'contracts/snapshot.txt')
    parser.add_argument('--previous', type=Path, default=ROOT / 'contracts/previous-release.txt')
    args = parser.parse_args()
    if not args.previous.exists():
        print('No previous-release snapshot; nothing to compare.')
        return
    findings = compare(args.previous, args.current)
    for finding in findings:
        print(finding)
    print(f'{len(findings)} contract change(s) incompatible with the previous release (reported, not failing).')


if __name__ == '__main__':
    main()
