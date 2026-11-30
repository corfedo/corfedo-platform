import { createContext } from 'react';
import type { BrowserContext } from '../../api/generated';
import { contextFilter } from './model';

/**
 * The query "Search in this context" opens: the context's `context:` filter by default. A frame whose contexts search does not know
 * provides another.
 */
export const ContextSearch = createContext<(entry: BrowserContext) => string>((entry) => contextFilter(entry.context.name));
