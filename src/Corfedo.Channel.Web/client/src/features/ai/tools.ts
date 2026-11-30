import {
  FileOutputIcon,
  FilePenIcon,
  FilesIcon,
  FileTextIcon,
  FolderTreeIcon,
  ListIcon,
  PackageIcon,
  SearchIcon,
  ShieldAlertIcon,
  SplitIcon,
  TerminalIcon,
  WrenchIcon,
  type LucideIcon,
} from 'lucide-react';

/*
 * Corfedo AI's core tools in the fixed order of a run's tool list, with the name people read and the icon of the timeline and the trace.
 * A profile chooses from every tool but list_repositories, which runs offer with every other catalog tool, and the file tools, which the
 * profile's Files switch offers.
 */
export const coreTools = [
  { name: 'list_repositories', label: 'List repositories', icon: ListIcon, profile: false },
  { name: 'search_code', label: 'Search code', icon: SearchIcon, profile: true },
  { name: 'find_usages', label: 'Find usages', icon: SearchIcon, profile: true },
  { name: 'read_file', label: 'Read files', icon: FileTextIcon, profile: true },
  { name: 'list_tree', label: 'List directories', icon: FolderTreeIcon, profile: true },
  { name: 'list_dependencies', label: 'List dependencies', icon: PackageIcon, profile: true },
  { name: 'find_package', label: 'Find packages', icon: PackageIcon, profile: true },
  { name: 'list_security_findings', label: 'List security findings', icon: ShieldAlertIcon, profile: true },
  { name: 'get_security_finding', label: 'Read security findings', icon: ShieldAlertIcon, profile: true },
  { name: 'list_advisories', label: 'List advisories', icon: ShieldAlertIcon, profile: true },
  { name: 'get_advisory', label: 'Read advisories', icon: ShieldAlertIcon, profile: true },
  { name: 'run_script', label: 'Run scripts', icon: TerminalIcon, profile: true },
  { name: 'files_list', label: 'List conversation files', icon: FilesIcon, profile: false },
  { name: 'files_read', label: 'Read conversation files', icon: FileTextIcon, profile: false },
  { name: 'files_write', label: 'Write conversation files', icon: FilePenIcon, profile: false },
  { name: 'files_edit', label: 'Edit conversation files', icon: FilePenIcon, profile: false },
  { name: 'return_artifact', label: 'Return artifacts', icon: FileOutputIcon, profile: false },
  { name: 'delegate', label: 'Delegate to subagents', icon: SplitIcon, profile: true },
] as const satisfies readonly { name: string; label: string; icon: LucideIcon; profile: boolean }[];

export type CoreToolName = (typeof coreTools)[number]['name'];

/** The Files switch of a profile: it offers the tools that write the conversation's files and return them as artifacts. */
const filesSwitch = { name: 'files', label: 'Write files', icon: FilePenIcon, profile: true };

/** The tools a profile chooses from, in the run's order. */
export const profileTools = [
  ...coreTools.filter((tool) => tool.profile && tool.name !== 'delegate'),
  filesSwitch,
  ...coreTools.filter((tool) => tool.name === 'delegate'),
];

const byName = new Map<string, { name: string; label: string; icon: LucideIcon }>(
  [...coreTools, filesSwitch].map((tool) => [tool.name, tool]),
);

export const isCoreTool = (name: string | null | undefined): name is CoreToolName => !!name && coreTools.some((tool) => tool.name === name);

/** A tool's name as people read it; a tool of the caller's application keeps its own name. */
export const toolLabel = (name: string) => byName.get(name)?.label ?? name;

/** A tool's icon; tools of the caller's application have the wrench. */
export const toolIcon = (name: string | null | undefined): LucideIcon => (name ? byName.get(name)?.icon : undefined) ?? WrenchIcon;
