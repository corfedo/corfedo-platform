import { describe, expect, it } from 'vitest';
import table from 'virtual:code-icons';
import { fileIcon, folderIcon, languageIcon } from './resolve';

// The package's own associations, so the tests also check that the build reads them.
describe('code icons', () => {
  it('resolves exact names case-insensitively, compound and single extensions, dotfiles and names without an extension', () => {
    expect(fileIcon(table, 'Dockerfile', 'dark')).toBe('docker');
    expect(fileIcon(table, 'docs/README.md', 'dark')).toBe('readme');
    expect(fileIcon(table, 'src/types.d.ts', 'dark')).toBe('typescript-def');
    expect(fileIcon(table, 'src/App.test.tsx', 'dark')).toBe('test-jsx');
    expect(fileIcon(table, 'src/main.rs', 'dark')).toBe('rust');
    expect(fileIcon(table, '.gitignore', 'dark')).toBe('git');
    expect(fileIcon(table, 'app/.env.local', 'dark')).toBe('tune');
    expect(fileIcon(table, 'app/.env', 'dark')).toBe(table.fileExtensions.env);
    expect(fileIcon(table, 'configure.ac', 'dark')).toBe(table.fileExtensions.sh);
    expect(fileIcon(table, 'LICENSE', 'dark')).toBe(table.fileNames.license);
    expect(fileIcon(table, 'bin/unknown-tool', 'dark')).toBe(table.file);
  });

  it('uses the language for workflow files and unknown extensions', () => {
    expect(fileIcon(table, '.github/workflows/ci.yml', 'dark')).toBe('github-actions-workflow');
    expect(fileIcon(table, 'config/app.yml', 'dark')).toBe('yaml');
    expect(fileIcon(table, 'scripts/run', 'dark', 'python')).toBe('python');
  });

  it('resolves special folders with open variants and the default folder', () => {
    expect(folderIcon(table, '.github', 'dark')).toBe('folder-github');
    expect(folderIcon(table, 'crates/core/SRC', 'dark')).toBe('folder-src');
    expect(folderIcon(table, 'node_modules', 'dark', true)).toBe('folder-node-open');
    expect(folderIcon(table, 'quux', 'dark')).toBe('folder');
    expect(folderIcon(table, 'quux', 'dark', true)).toBe('folder-open');
  });

  it('resolves engine language labels, through a file name where the theme has no language id', () => {
    expect(languageIcon(table, 'rust', 'dark')).toBe('rust');
    expect(languageIcon(table, 'csharp', 'dark')).toBe('csharp');
    expect(languageIcon(table, 'kotlin', 'dark', 'x.kt')).toBe(table.fileExtensions.kt);
    expect(languageIcon(table, 'protobuf', 'dark', 'x.proto')).toBe('proto');
    expect(languageIcon(table, 'gomod', 'dark', 'go.mod')).toBe(table.fileNames['go.mod']);
    expect(languageIcon(table, 'gomod', 'dark')).toBeUndefined();
    expect(languageIcon(table, 'autoconf', 'dark', 'configure.ac')).toBe(table.fileExtensions.sh);
    expect(languageIcon(table, 'dotenv', 'dark', '.env')).toBe(table.fileExtensions.env);
    expect(languageIcon(table, 'zig', 'dark')).toBe(table.fileExtensions.zig);
    expect(languageIcon(table, 'text', 'dark')).toBe(table.languageIds.plaintext);
  });

  it('chooses light variants in the light theme', () => {
    const [dark, light] = Object.entries(table.light)[0];
    expect(dark).not.toBe(light);
    expect(fileIcon({ ...table, fileExtensions: { x: dark } }, 'a.x', 'light')).toBe(light);
    expect(fileIcon({ ...table, fileExtensions: { x: dark } }, 'a.x', 'dark')).toBe(dark);
  });
});
