import { useEffect, useState } from 'react';
import { useTheme } from '../../app/theme';
import { languageIconFile } from '../languages';
import { cn } from '../utils';
import { fileIcon, folderIcon, languageIcon, type IconTable } from './resolve';

/*
 * File, folder and language icons: colored Material Icon Theme SVGs served by the client,
 * decorative beside a visible name. The association table is a separate chunk loaded on first use; until it arrives the icon's
 * space stays empty.
 */

let table: IconTable | undefined;
let loading: Promise<IconTable> | undefined;
const load = () => (loading ??= import('virtual:code-icons').then((module) => (table = module.default)));

function useIconTable() {
  const [current, setCurrent] = useState(table);
  useEffect(() => {
    if (!current) void load().then(setCurrent);
  }, [current]);
  return current;
}

function Icon({ name, className }: { name?: string; className?: string }) {
  const classes = cn('size-4 shrink-0', className);
  return name ? (
    <img src={`/code-icons/${name}.svg`} alt="" aria-hidden="true" draggable={false} className={classes} />
  ) : (
    <span aria-hidden="true" className={classes} />
  );
}

/** The icon of a file, or of a folder with `directory` (`open` for its open variant). `language` is the engine's label when known. */
export function FileTypeIcon({
  path,
  directory,
  open,
  language,
  className,
}: {
  path: string;
  directory?: boolean;
  open?: boolean;
  language?: string;
  className?: string;
}) {
  const icons = useIconTable();
  const { resolved } = useTheme();
  return (
    <Icon
      className={className}
      name={icons && (directory ? folderIcon(icons, path, resolved, open) : fileIcon(icons, path, resolved, language))}
    />
  );
}

/** The icon of an engine language label; an empty space of the same size when the theme has none. */
export function LanguageIcon({ language, className }: { language: string; className?: string }) {
  const icons = useIconTable();
  const { resolved } = useTheme();
  return <Icon className={className} name={icons && languageIcon(icons, language, resolved, languageIconFile(language))} />;
}
