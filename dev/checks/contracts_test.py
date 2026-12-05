"""Rules of the contract check (contracts.py) on small snapshots."""
import contextlib
import io
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contracts

JOB = 'job area.sync 2 aaaa global::Area.Sync subject tenant'
DOCUMENT = '''document ai.events.Payload global::Payload
  discriminator kind
  union started global::Started
type global::Started
  property id global::System.Guid required
  property kind global::Kind required
enum global::Kind int
  First="first"'''
KINDS = 'TenantAccess=1\nNode=8'
FAILURES = 'Internal=0\nNotFound=2'
SCHEMA = '''migration 20260101000000_Baseline
table ai.events
  column Id uuid required
  column Note character varying(200)
table system.installation
  column Id integer required default GENERATED ALWAYS AS IDENTITY'''
GRANTS = '''set Runtime
  GRANT USAGE ON SCHEMA ai TO "runtime_role";
  GRANT SELECT ON ai.events TO "runtime_role";
set Webhooks
  GRANT SELECT ON system.installation TO "runtime_role";'''
PROPS = '<Project><PropertyGroup><Version>{1}</Version><CorfedoRunsBeside>{0}</CorfedoRunsBeside></PropertyGroup></Project>'


def snapshot(jobs=JOB + '\n  property Id long required', strict=DOCUMENT, kinds=KINDS, failures=FAILURES):
    return f'[failures]\n{failures}\n[change-kinds]\n{kinds}\n[strict-documents]\n{strict}\n[schema]\n{SCHEMA}\n[grants]\n{GRANTS}\n[jobs]\n{jobs}\n'


class Rules(unittest.TestCase):
    def findings(self, **changes):
        return contracts.compare(snapshot(), snapshot(**changes))

    def assertFinding(self, text, **changes):
        findings = self.findings(**changes)
        self.assertTrue(any(text in finding for finding in findings), findings)

    def test_unchanged_snapshot_has_no_findings(self):
        self.assertEqual(self.findings(), [])

    def test_real_snapshot_compared_with_itself_has_no_findings(self):
        text = (contracts.ROOT / 'contracts/snapshot.txt').read_text()
        self.assertEqual(contracts.compare(text, text), [])

    def test_job_digest_changed_under_the_same_revision(self):
        self.assertFinding('policy changed under revision 2', jobs='job area.sync 2 bbbb global::Area.Sync subject tenant')

    def test_job_digest_changed_under_a_new_revision(self):
        self.assertEqual(self.findings(jobs='job area.sync 3 bbbb global::Area.Sync subject tenant\n  property Id long required'), [])

    def test_job_revision_lowered(self):
        self.assertFinding('policy revision 1 is lower than 2', jobs='job area.sync 1 bbbb global::Area.Sync subject tenant')

    def test_job_argument_type_changed(self):
        self.assertFinding('argument type changed', jobs='job area.sync 3 bbbb global::Area.Other subject tenant\n  property Id long required')

    def test_job_argument_members_follow_json_rules(self):
        self.assertFinding('property Name added as required',
                           jobs=JOB + '\n  property Id long required\n  property Name string required')
        self.assertEqual(self.findings(jobs=JOB + '\n  property Id long required\n  property Name string?'), [])
        self.assertFinding('property Id changed type', jobs=JOB + '\n  property Id string required')

    def test_job_nested_type_follows_json_rules(self):
        before = snapshot(jobs=JOB + '\nenum global::Cause int\n  Person=0')
        after = snapshot(jobs=JOB + '\nenum global::Cause int\n  Person=0\n  Administrator=1')
        self.assertTrue(any('value Administrator added' in finding for finding in contracts.compare(before, after)))

    def test_job_removed(self):
        self.assertFinding('job area.sync: removed', jobs='job area.other 1 cccc global::Area.Other')

    def test_strict_document_added_optional_property(self):
        self.assertFinding("property note added; the previous release's reader rejects unknown members",
                           strict=DOCUMENT.replace('  property kind', '  property note string?\n  property kind'))

    def test_strict_document_removed_optional_property(self):
        before = snapshot(strict=DOCUMENT.replace('  property kind', '  property note string?\n  property kind'))
        self.assertTrue(any('property note removed' in finding for finding in contracts.compare(before, snapshot())))

    def test_strict_document_added_union_case(self):
        self.assertFinding('union stopped added', strict=DOCUMENT.replace('  union started', '  union started global::Started\n  union stopped'))

    def test_strict_document_added_enum_value(self):
        self.assertFinding('value Second added', strict=DOCUMENT + '\n  Second="second"')

    def test_strict_document_changed_enum_value(self):
        self.assertFinding('value First changed from "first" to "uno"', strict=DOCUMENT.replace('First="first"', 'First="uno"'))

    def test_strict_document_changed_discriminator(self):
        self.assertFinding('discriminator changed from kind to type', strict=DOCUMENT.replace('discriminator kind', 'discriminator type'))

    def test_strict_document_added_and_removed_discriminator(self):
        without = DOCUMENT.replace('  discriminator kind\n', '')
        self.assertFinding('discriminator kind removed', strict=without)
        self.assertTrue(any('discriminator kind added' in finding for finding in contracts.compare(snapshot(strict=without), snapshot())))

    def test_strict_type_listed_once_for_two_documents(self):
        """A snapshot that lists a type two strict documents reach once compares equal to itself; a change of it is a strict finding."""
        shared = DOCUMENT + '\ndocument ai.other.Payload global::Other\n  property started global::Started required'
        before = snapshot(strict=shared)
        self.assertEqual(contracts.compare(before, before), [])
        after = snapshot(strict=shared.replace('  property kind', '  property note string?\n  property kind'))
        self.assertIn("type global::Started: property note added; the previous release's reader rejects unknown members",
                      contracts.compare(before, after))

    def test_change_kind_removed(self):
        self.assertFinding('change kind Node=8: removed or renumbered', kinds='TenantAccess=1')

    def test_change_kind_renumbered(self):
        self.assertFinding('change kind Node=8: removed or renumbered', kinds='TenantAccess=1\nNode=9')

    def test_change_kind_added(self):
        self.assertEqual(self.findings(kinds=KINDS + '\nScimDirectory=20'), [])

    def test_failure_code_removed(self):
        self.assertFinding('failure NotFound=2: removed or renumbered', failures='Internal=0')

    def test_failure_code_renumbered(self):
        self.assertFinding('failure NotFound=2: removed or renumbered', failures='Internal=0\nNotFound=3')

    def test_failure_code_added(self):
        self.assertEqual(self.findings(failures=FAILURES + '\nConflict=3'), [])


class Declaration(unittest.TestCase):
    def test_release_header(self):
        release, sections = contracts.parse('release 0.0.3\n' + snapshot())
        self.assertEqual(release, '0.0.3')
        self.assertEqual(sections, contracts.parse(snapshot())[1])
        self.assertIsNone(contracts.parse(snapshot())[0])

    def test_line_before_the_first_section(self):
        self.assertRaises(ValueError, contracts.parse, 'release 0.0.3\nrelease 0.0.4\n' + snapshot())

    def test_duplicate_block_in_a_section(self):
        duplicate = snapshot(strict=DOCUMENT + '\ntype global::Started\n  property id global::System.Guid required')
        self.assertRaisesRegex(ValueError, r'type global::Started appears twice in \[strict-documents\]', contracts.parse, duplicate)

    def test_baseline_is_the_newest_declared_release(self):
        self.assertEqual(contracts.baseline(PROPS.format('0.0.9; 0.0.10;0.0.2', '0.0.11')), '0.0.10')
        self.assertIsNone(contracts.baseline(PROPS.format('', '0.0.11')))

    def test_findings_fail(self):
        with tempfile.TemporaryDirectory() as directory:
            previous, current = Path(directory) / 'previous.txt', Path(directory) / 'current.txt'
            previous.write_text('release 0.0.3\n' + snapshot())
            current.write_text(snapshot(kinds='TenantAccess=1'))
            check = [sys.executable, str(Path(contracts.__file__)), '--previous', str(previous), '--current']
            failed = subprocess.run(check + [str(current)], capture_output=True, text=True)
            self.assertEqual(failed.returncode, 1, failed.stdout + failed.stderr)
            self.assertIn('change kind Node=8', failed.stdout)
            self.assertEqual(subprocess.run(check + [str(previous)], capture_output=True).returncode, 0)


class Checkout(unittest.TestCase):
    """A temporary checkout with contracts/, Version and the CorfedoRunsBeside declaration."""
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        (self.root / 'contracts').mkdir()

    def declare(self, releases, previous=None, version='0.0.4'):
        (self.root / 'Directory.Build.props').write_text(PROPS.format(releases, version))
        if previous is None:
            (self.root / contracts.PREVIOUS).unlink(missing_ok=True)
        else:
            (self.root / contracts.PREVIOUS).write_text(previous)


class VerifyRelease(Checkout):
    """Commits tagged v0.0.1, v0.0.2 and v0.0.3-rc.1, then the verified revision tagged v0.0.3 with Version 0.0.3; each adds a migration
    and changes the model snapshot."""
    def setUp(self):
        super().setUp()
        self.declare('')
        self.git('init', '-q')
        self.migrations = self.root / contracts.MIGRATIONS
        self.migrations.mkdir(parents=True)
        for tag in ('v0.0.1', 'v0.0.2', 'v0.0.3-rc.1', 'v0.0.3'):
            (self.root / 'contracts/snapshot.txt').write_text(f'snapshot of {tag}\n')
            (self.migrations / f'{tag}_Change.cs').write_text(f'migration of {tag}\n')
            (self.migrations / 'CorfedoDbContextModelSnapshot.cs').write_text(f'model of {tag}\n')
            self.git('add', '-A')
            self.git('commit', '-q', '-m', tag)
            self.git('tag', tag)

    def git(self, *command):
        subprocess.run(['git', '-c', 'user.name=Test', '-c', 'user.email=test@example.com', '-c', 'commit.gpgsign=false',
                        '-c', 'tag.gpgsign=false', *command], cwd=self.root, check=True, capture_output=True)

    def verify(self, releases, previous=None, version='0.0.3'):
        self.declare(releases, previous, version)
        contracts.verify_release(self.root, 'HEAD')

    def commit(self, message, tag=None):
        self.git('add', '-A')
        self.git('commit', '-q', '--allow-empty', '-m', message)
        if tag: self.git('tag', tag)

    def test_newest_release_tag_with_its_snapshot(self):
        self.verify('0.0.1;0.0.2', 'release 0.0.2\nsnapshot of v0.0.2\n')

    def test_wrong_baseline(self):
        with self.assertRaisesRegex(SystemExit, 'declares 0.0.1 as its newest release, but the newest release tag lower than Version 0.0.3 is 0.0.2'):
            self.verify('0.0.1', 'release 0.0.1\nsnapshot of v0.0.1\n')

    def test_release_of_its_own_version_is_not_its_baseline(self):
        with self.assertRaisesRegex(SystemExit, 'the newest release tag lower than Version 0.0.3 is 0.0.2'):
            self.verify('0.0.3', 'release 0.0.3\nsnapshot of v0.0.3\n')

    def test_no_lower_release_tag(self):
        with self.assertRaisesRegex(SystemExit, 'declares 0.0.1 as its newest release, but no release tag is lower than Version 0.0.1'):
            self.verify('0.0.1', 'release 0.0.1\nsnapshot of v0.0.1\n', '0.0.1')

    def test_release_tags_need_not_be_ancestors(self):
        """Release tags sit on replays of the development history, so none is an ancestor of the verified revision."""
        self.git('checkout', '-q', '--orphan', 'replayed')
        self.commit('next release')
        self.assertEqual(subprocess.check_output(['git', 'tag', '--merged', 'HEAD'], cwd=self.root), b'')
        for version in ('0.0.4', '0.0.4-rc.1'):
            with self.subTest(version=version):
                self.verify('0.0.3', 'release 0.0.3\nsnapshot of v0.0.3\n', version)

    def test_patch_line_beside_a_newer_minor_release(self):
        (self.root / 'contracts/snapshot.txt').write_text('snapshot of v0.1.0\n')
        (self.migrations / 'v0.1.0_Change.cs').write_text('migration of v0.1.0\n')
        self.commit('v0.1.0', 'v0.1.0')
        self.commit('next minor release')
        self.verify('0.0.3;0.1.0', 'release 0.1.0\nsnapshot of v0.1.0\n', '0.1.1')
        self.git('checkout', '-q', '-b', 'patches', 'v0.0.3')
        self.commit('next patch release')
        self.verify('0.0.3', 'release 0.0.3\nsnapshot of v0.0.3\n', '0.0.4')
        with self.assertRaisesRegex(SystemExit, 'the newest release tag lower than Version 0.0.4 is 0.0.3'):
            self.verify('0.1.0', 'release 0.1.0\nsnapshot of v0.1.0\n', '0.0.4')

    def test_release_candidate_tag_is_not_a_release(self):
        self.git('tag', '-d', 'v0.0.3')
        self.verify('0.0.2', 'release 0.0.2\nsnapshot of v0.0.2\n')

    def test_previous_release_file_differs(self):
        for previous in (None, 'release 0.0.2\nsnapshot of v0.0.1\n', 'release 0.0.1\nsnapshot of v0.0.2\n'):
            with self.subTest(previous=previous), self.assertRaisesRegex(SystemExit, 'is not the snapshot of release 0.0.2'):
                self.verify('0.0.2', previous)

    def test_no_release_declared(self):
        self.verify('')
        with self.assertRaisesRegex(SystemExit, 'declares no release, but'):
            self.verify('', 'release 0.0.2\nsnapshot of v0.0.2\n')

    def verify_after(self, change):
        """Verifies a commit after v0.0.3 with Version 0.0.4 that applies change to the migrations directory."""
        change(self.migrations)
        self.commit('change')
        self.verify('0.0.3', 'release 0.0.3\nsnapshot of v0.0.3\n', '0.0.4')

    def test_released_migrations_unchanged(self):
        self.verify_after(lambda _: None)

    def test_model_snapshot_changed_and_migration_added(self):
        def change(migrations):
            (migrations / 'CorfedoDbContextModelSnapshot.cs').write_text('model of the next release\n')
            (migrations / 'v0.0.4_Change.cs').write_text('migration of v0.0.4\n')
        self.verify_after(change)

    def test_released_migration_edited(self):
        with self.assertRaisesRegex(SystemExit, r'Migrations of release 0.0.3 are changed or deleted: src/Corfedo.Data/Migrations/v0.0.2_Change.cs\.'):
            self.verify_after(lambda migrations: (migrations / 'v0.0.2_Change.cs').write_text('edited\n'))

    def test_released_migration_deleted(self):
        with self.assertRaisesRegex(SystemExit, r'changed or deleted: src/Corfedo.Data/Migrations/v0.0.1_Change.cs, src/Corfedo.Data/Migrations/v0.0.3_Change.cs\.'):
            self.verify_after(lambda migrations: [(migrations / f'{tag}_Change.cs').unlink() for tag in ('v0.0.1', 'v0.0.3')])


class Main(Checkout):
    """main() with the declaration and contracts/ of the temporary checkout."""
    def main(self, releases, previous=None, current=snapshot()):
        self.declare(releases, previous)
        (self.root / 'contracts/snapshot.txt').write_text(current)
        output = io.StringIO()
        with mock.patch.object(sys, 'argv', ['contracts.py']), contextlib.redirect_stdout(output):
            try:
                contracts.main(self.root)
            except SystemExit as error:
                return error.code, output.getvalue()
        return 0, output.getvalue()

    def test_no_release_declared(self):
        self.assertEqual(self.main(''), (0, 'CorfedoRunsBeside declares no release; nothing to compare.\n'))
        code, _ = self.main('', 'release 0.0.2\n' + snapshot())
        self.assertIn('declares no release, but', code)

    def test_declared_release_without_its_snapshot(self):
        for previous in (None, 'release 0.0.1\n' + snapshot()):
            with self.subTest(previous=previous):
                code, output = self.main('0.0.1;0.0.2', previous)
                self.assertIn('is not the snapshot of release 0.0.2', code)
                self.assertEqual(output, '')

    def test_declared_release_is_compared(self):
        self.assertEqual(self.main('0.0.2', 'release 0.0.2\n' + snapshot()),
                         (0, '0 contract change(s) incompatible with the previous release.\n'))
        code, output = self.main('0.0.2', 'release 0.0.2\n' + snapshot(), snapshot(kinds='TenantAccess=1'))
        self.assertEqual(code, 1)
        self.assertIn('change kind Node=8: removed or renumbered', output)


if __name__ == '__main__':
    unittest.main()
