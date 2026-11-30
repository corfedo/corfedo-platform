import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { dirname, join } from 'node:path';
import type { Plugin } from 'vite';

/*
 * File, folder and language icons from Material Icon Theme. The package's VS Code manifest
 * becomes the module `virtual:code-icons` (its associations, without paths, with the engine's meaning of `.ac`), and the SVGs it references are served in
 * development and emitted under `code-icons/` in builds, with the package's license. Nothing is generated into the source tree.
 */

const id = 'virtual:code-icons';
const resolved = `\0${id}`;
export const iconDirectory = 'code-icons';

type Manifest = {
  iconDefinitions: Record<string, { iconPath: string }>;
  file: string;
  folder: string;
  fileNames: Record<string, string>;
  fileExtensions: Record<string, string>;
  languageIds: Record<string, string>;
  folderNames: Record<string, string>;
  folderNamesExpanded: Record<string, string>;
  light: {
    fileNames?: Record<string, string>;
    fileExtensions?: Record<string, string>;
    languageIds?: Record<string, string>;
    folderNames?: Record<string, string>;
    folderNamesExpanded?: Record<string, string>;
  };
};

function packageRoot() {
  return dirname(createRequire(import.meta.url).resolve('material-icon-theme/package.json'));
}

function load() {
  const root = packageRoot();
  const manifest = JSON.parse(readFileSync(join(root, 'dist/material-icons.json'), 'utf8')) as Manifest;
  // Each icon's file name without the directory and `.svg`.
  const files = new Map(
    Object.entries(manifest.iconDefinitions).map(([name, definition]) => [name, definition.iconPath.replace(/^.*\//, '')]),
  );
  // Folder icons have open variants named `<icon>-open`; light variants replace an icon for the light theme.
  // The engine classifies `.ac` files as Autoconf; the theme gives the extension its AC3D model icon. They take the shell icon.
  const fileExtensions = { ...manifest.fileExtensions, ac: manifest.fileExtensions.sh };
  const table = {
    file: manifest.file,
    folder: manifest.folder,
    fileNames: manifest.fileNames,
    fileExtensions,
    languageIds: manifest.languageIds,
    folderNames: manifest.folderNames,
    light: Object.fromEntries(
      (['fileNames', 'fileExtensions', 'languageIds', 'folderNames', 'folderNamesExpanded'] as const)
        .flatMap((map) => Object.entries(manifest.light[map] ?? {}).map(([key, light]): [string, string] => [manifest[map][key], light]))
        .filter(([dark, light]) => dark && dark !== light),
    ),
  };
  const referenced = new Set([
    table.file,
    table.folder,
    `${table.folder}-open`,
    ...Object.values(table.fileNames),
    ...Object.values(table.fileExtensions),
    ...Object.values(table.languageIds),
    ...Object.values(table.folderNames).flatMap((name) => [name, `${name}-open`]),
    ...Object.values(table.light),
  ]);
  const icons = [...referenced].filter((name) => files.has(name)).map((name) => ({ name, path: join(root, 'icons', files.get(name)!) }));
  return { table, icons, license: join(root, 'LICENSE') };
}

export function codeIcons(): Plugin {
  let data: ReturnType<typeof load> | undefined;
  const loaded = () => (data ??= load());
  return {
    name: 'corfedo-code-icons',
    resolveId: (source) => (source === id ? resolved : undefined),
    load: (module) => (module === resolved ? `export default ${JSON.stringify(loaded().table)};` : undefined),
    configureServer(server) {
      server.middlewares.use(`/${iconDirectory}/`, (request, response, next) => {
        const name = decodeURIComponent((request.url ?? '').replace(/^\//, '').replace(/\.svg(\?.*)?$/, ''));
        const icon = loaded().icons.find((item) => item.name === name);
        if (!icon) return next();
        response.setHeader('Content-Type', 'image/svg+xml');
        response.end(readFileSync(icon.path));
      });
    },
    generateBundle() {
      const { icons, license } = loaded();
      for (const icon of icons)
        this.emitFile({ type: 'asset', fileName: `${iconDirectory}/${icon.name}.svg`, source: readFileSync(icon.path) });
      this.emitFile({ type: 'asset', fileName: 'licenses/material-icon-theme.txt', source: readFileSync(license) });
    },
  };
}
