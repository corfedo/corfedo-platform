import { createContext, useContext } from 'react';
import type { BrowserRepository } from '../../../api/generated';

/**
 * Where the repository's pages are shown: the shared repository page (`/repositories/:id`) or the workspace administrators' details
 * page under Settings (`/settings/repositories/:id`). Links between the tabs and the page Delete returns to follow it.
 */
export type RepositoryFrame = 'shared' | 'settings';

/** The repository a layout loaded and the frame it is shown in, for its pages. */
export const RepositoryContext = createContext<{ repository: BrowserRepository; frame: RepositoryFrame } | undefined>(undefined);

function useRepositoryContext() {
  const value = useContext(RepositoryContext);
  if (!value) throw new Error('A repository page is used outside a repository layout.');
  return value;
}

export const useRepository = () => useRepositoryContext().repository;
export const useRepositoryFrame = () => useRepositoryContext().frame;

/** A published build exists, so code and README can be read. */
export const browsable = (repository: BrowserRepository) => !!repository.publishedCommit;
