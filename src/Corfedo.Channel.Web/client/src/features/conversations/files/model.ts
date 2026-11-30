import type { BrowserConversationFile, BrowserConversationFileVersion } from '../../../api/generated';

/*
 * The thread's files as the Files view and the preview show them.
 */

/** Versions above this size show their facts and Download instead of their content. */
export const previewLimit = 1024 * 1024;

const types: Record<string, { name: string; language?: string }> = {
  'text/markdown': { name: 'Markdown', language: 'markdown' },
  'text/csv': { name: 'CSV' },
  'text/tab-separated-values': { name: 'TSV' },
  'application/json': { name: 'JSON', language: 'json' },
  'application/yaml': { name: 'YAML', language: 'yaml' },
  'text/vnd.mermaid': { name: 'Mermaid', language: 'mermaid' },
  'text/html': { name: 'HTML', language: 'html' },
  'image/svg+xml': { name: 'SVG', language: 'xml' },
  'application/xml': { name: 'XML', language: 'xml' },
  'text/plain': { name: 'Text' },
};

/** The type people read for a media type; an unknown one shows as it is. */
export const typeName = (mediaType: string) => types[mediaType]?.name ?? mediaType;

/** The highlighting language of a media type, if any. */
export const typeLanguage = (mediaType: string) => types[mediaType]?.language;

/** The last part of a path. */
export const fileName = (path: string) => path.slice(path.lastIndexOf('/') + 1);

/** A file's current version: the first, as versions are newest first. */
export const current = (file: BrowserConversationFile) => file.versions[0]!;

/** A version of a file of the list, if it has it. */
export const versionOf = (
  files: BrowserConversationFile[] | undefined,
  path: string,
  version: number,
): { file: BrowserConversationFile; version: BrowserConversationFileVersion } | undefined => {
  const file = files?.find((item) => item.path === path);
  const found = file?.versions.find((item) => Number(item.version) === version);
  return file && found ? { file, version: found } : undefined;
};

/** Where a version came from, such as "Message 3", or undefined for a version no answer wrote. */
export const origin = (version: BrowserConversationFileVersion) =>
  version.messageOrdinal == null ? undefined : `Message ${version.messageOrdinal}`;
