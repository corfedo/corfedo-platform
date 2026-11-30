/*
 * Resolves file, folder and language names to Material Icon Theme icons. The table is the
 * package's association data (`virtual:code-icons`); this module only reads it, so it is tested with a small table.
 */

export type IconTable = {
  /** The default file and folder icons; a folder's open variant is `<icon>-open`. */
  file: string;
  folder: string;
  /** File names (some with a parent directory, such as `.config/graphqlrc`), extensions without the leading dot (`d.ts`), language ids and folder names. */
  fileNames: Record<string, string>;
  fileExtensions: Record<string, string>;
  languageIds: Record<string, string>;
  folderNames: Record<string, string>;
  /** Icons replaced in the light theme. */
  light: Record<string, string>;
};

export type Theme = 'light' | 'dark';

// The GitHub Actions language the editor assigns to workflow files.
const workflow = /(^|\/)\.github\/workflows\/[^/]+\.ya?ml$/i;

const themed = (table: IconTable, icon: string, theme: Theme) => (theme === 'light' ? (table.light[icon] ?? icon) : icon);

/**
 * A file's icon: its exact name, case-insensitively (also with its parent directories for associations that name them),
 * then GitHub Actions for workflow files, the longest matching compound extension, the single extension, the language id
 * (`language`) and the default file icon. As in VS Code, a dotfile's name after the dot counts as an extension, so `.env`
 * matches the `env` extension.
 */
export function fileIcon(table: IconTable, path: string, theme: Theme, language?: string) {
  const lower = path.toLowerCase();
  const segments = lower.split('/');
  const name = segments[segments.length - 1];
  for (let start = 0; start < segments.length; start++) {
    const suffix = segments.slice(start).join('/');
    const icon = table.fileNames[suffix] ?? table.fileNames[path.split('/').slice(start).join('/')];
    if (icon) return themed(table, icon, theme);
  }
  if (workflow.test(path) && table.languageIds['github-actions-workflow'])
    return themed(table, table.languageIds['github-actions-workflow'], theme);
  for (let dot = name.indexOf('.'); dot >= 0; dot = name.indexOf('.', dot + 1)) {
    const icon = table.fileExtensions[name.slice(dot + 1)];
    if (icon) return themed(table, icon, theme);
  }
  const icon = language ? table.languageIds[language] : undefined;
  return themed(table, icon ?? table.file, theme);
}

/** A folder's icon by its name, case-insensitively, or the default folder icon; `open` selects the open variant. */
export function folderIcon(table: IconTable, path: string, theme: Theme, open = false) {
  const name = path.replace(/\/+$/, '').split('/').pop()!.toLowerCase();
  const icon = table.folderNames[name] ?? table.folder;
  return themed(table, open ? `${icon}-open` : icon, theme);
}

// Engine labels whose language id in the theme differs.
const languageIds: Record<string, string> = { text: 'plaintext' };

/**
 * A language's icon by the engine's language label: the theme's language id or the label read as an extension, else the icon of
 * `iconFile`, a file name that stands for the label (such as `go.mod` for `gomod`); undefined when there is none.
 */
export function languageIcon(table: IconTable, language: string, theme: Theme, iconFile?: string) {
  const label = language.toLowerCase();
  const icon = table.languageIds[languageIds[label] ?? label] ?? table.fileExtensions[label];
  if (icon) return themed(table, icon, theme);
  return iconFile ? fileIcon(table, iconFile, theme) : undefined;
}
