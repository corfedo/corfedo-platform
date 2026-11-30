import { Link } from '@tanstack/react-router';
import { useSecurityScope } from '../../app/context';
import { offered, useWriteAction } from '../../app/writeAction';
import { PageTitle } from '../../components/Primitives';
import { LinkTile, linkTileGrid } from '../../components/corfedo/LinkTile';
import { sourceOptions } from './options';
import { OptionIcon } from './parts';

/** Choose how to connect: one tile per setup option, each opening its setup page. */
export function SourcePickerPage() {
  const writable = offered(useWriteAction('SourcesWrite'));
  const trail = (
    <Link to="/settings/sources" className="hover:underline">
      Sources
    </Link>
  );
  return (
    <>
      <PageTitle title="Add connection" trail={trail}>
        {writable && 'Choose the code host and the credential to connect with.'}
      </PageTitle>
      {writable ? (
        <SourceOptionTiles />
      ) : (
        <p className="text-muted-foreground">You do not have permission to add connections in this workspace.</p>
      )}
    </>
  );
}

export function SourceOptionTiles() {
  return (
    <nav aria-label="Setup options">
      <ul className={linkTileGrid}>
        {sourceOptions.map((item) => (
          <li key={item.id} className="grid">
            <LinkTile
              to="/settings/sources/new/$option"
              params={{ option: item.id }}
              icon={<OptionIcon option={item} />}
              title={item.title}
              line={item.line}
            />
          </li>
        ))}
      </ul>
    </nav>
  );
}
