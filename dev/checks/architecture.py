#!/usr/bin/env python3
"""Validate the project graph and source boundaries."""
from pathlib import Path
import re
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
# The allowed project references, compared in both directions: each listed reference must exist and no other may. Host references everything;
# Generators (the source generator) and Analyzers (the Roslyn analyzers) reference no product project.
ALLOWED = {
    'Contracts': set(), 'Data': set(),
    'Tools': {'Contracts'},
    'Client': {'Contracts'},
    'Runtime': {'Contracts', 'Data'},
    'Identity': {'Contracts', 'Data', 'Runtime'},
    'Features': {'Contracts', 'Data', 'Runtime', 'Identity'},
    'Intelligence': {'Features'},
    'Ai': {'Contracts', 'Data', 'Runtime', 'Tools'},
    'Channel.Web': {'Contracts'}, 'Channel.Api': {'Contracts', 'Tools'}, 'Channel.Mcp': {'Contracts', 'Tools'},
    'Channel.Integrations': {'Features'},
    'Generators': set(), 'Analyzers': set(),
}
# The allowed edges between areas of the Features layer: (from areas, to areas), with the types each edge carries.
# A file under src/Corfedo.Features/<Area> or src/Corfedo.Intelligence may name its own area, the Engine helper and these edges.
FEATURE_EDGES = [
    ({'Repositories'}, {'Search'}),  # ReadAuthority, ReadAdmission, ReadBudget, RepositoryScopeResolution, AuthorizedRepositoryName, RoutingStore
    ({'Search'}, {'Repositories'}),  # RepositoryNameMatch
    ({'Search'}, {'Fleet'}),  # FleetPolicy, AcceptedArtifacts
    ({'Search', 'Access'}, {'Settings'}),  # TenantSettings, TenantSettingsSource, TenantSettingsWriter
    ({'Repositories'}, {'Settings'}),  # TenantSettings, TenantSettingsSource: the effective workspace build inputs
    ({'Access'}, {'Search'}),  # SearchDiagnosticsAccess
    ({'Access', 'Indexing', 'Sources', 'Fleet'}, {'Repositories'}),  # RepositoryLock, BuildInputs, IndexConfigurationValues
    ({'Repositories'}, {'Sources'}),  # SourceValues
    ({'Indexing'}, {'Sources'}),  # ForgeCredentialReader, ForgeHealth, ForgeThrottles
    ({'Sources', 'Fleet'}, {'Indexing'}),  # BuildClaims, BuildDecision
    ({'Indexing'}, {'Fleet'}),  # EngineCallAuthentication, EngineCaller, EngineNodeFences
    # FleetDatabaseClock, AcceptedArtifacts, the scope qualifiers, RepositoryLock, BuildClaims, EngineArtifactReader, EngineArtifactFormat,
    # ArtifactValidationException
    ({'Intelligence'}, {'Fleet', 'Search', 'Repositories', 'Indexing'}),
]
FEATURE_HELPERS = {'Engine'}
RUNTIME_CONCERNS = {'Persistence', 'Execution', 'Authorization', 'Hosting', 'Changes', 'Snapshots', 'Scheduling', 'Security', 'Audit', 'Paging',
                    'Configuration'}
# Options types Runtime may declare or bind. InvocationLifetimeOptions is declared in Contracts; Runtime's operation invocation binds it.
RUNTIME_OPTIONS = {'HostingOptions', 'DatabaseConnections', 'ChangeFeedOptions', 'SnapshotStoreOptions',
                   'SecretKeyOptions', 'StorageOptions', 'InvocationLifetimeOptions', 'AuditRetentionOptions',
                   'DatabaseBudgetOptions'}
# Host files that may declare endpoint mappings: the operation endpoint and the listeners.
HOST_ENDPOINT_FILES = {'Transport/OperationEndpoint.cs', 'Transport/Listeners.cs'}
COMMENTS = re.compile(r'//[^\n]*|/\*.*?\*/', re.S)
COMMENTS_AND_STRINGS = re.compile(r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"', re.S)
OPERATION_HANDLER = re.compile(r'\b(?:class|record)\b[^{;]*\bI(?:Stream)?OperationHandler\s*<')
HOSTED_SERVICE = re.compile(r'\bclass\s+(\w+)[^{;]*:[^{;]*\b(?:IHostedService|IHostedLifecycleService|BackgroundService|StartedBackgroundService|StartedTask)\b')
GRPC_SERVICE = re.compile(r'\bclass\s+\w+[^{;]*:\s*(?:global::)?(?:\w+\.)*\w+\.\w+Base\b')
# A static Map* method over a route builder or application: an endpoint-mapping class.
MAP_DECLARATION = re.compile(r'\bstatic\s+[\w.<>?\[\], ]+?\s+Map\w*\s*(?:<[^>]*>)?\s*\([^)]*\b(?:IEndpointRouteBuilder|RouteGroupBuilder|WebApplication)\b')
MAP_CALL = re.compile(r'\.\s*Map(?:Get|Post|Put|Patch|Delete|Methods|Group|Grpc\w*|Fallback\w*)\s*[<(]')


errors = []
for project in (ROOT / 'src').glob('*/*.csproj'):
    name = project.stem.removeprefix('Corfedo.')
    tree = ET.parse(project)
    referenced = set()
    for reference in tree.findall('.//ProjectReference'):
        path = (project.parent / reference.attrib['Include']).resolve()
        if not path.is_relative_to(ROOT / 'src') or not path.is_file():
            errors.append(f'{project}: external/missing project reference {path}')
        dependency = path.stem.removeprefix('Corfedo.')
        referenced.add(dependency)
        if name != 'Host' and dependency not in ALLOWED.get(name, set()):
            errors.append(f'{name} -> {dependency} violates dependency direction')
    if name != 'Host' and name not in ALLOWED:
        errors.append(f'{name} is not in the project reference table')
    for dependency in ALLOWED.get(name, set()) - referenced if name != 'Host' else ():
        errors.append(f'{name} -> {dependency} is in the project reference table but not referenced')
    for item in tree.findall('.//Protobuf'):
        path = item.attrib['Include']
        if 'engine' in path.lower():
            errors.append(f'{project}: engine proto compilation; the engine protocol comes from Corfedo.Engine.Protocol')
    for package in tree.findall('.//PackageReference'):
        package_name = package.attrib['Include']
        if package_name == 'Corfedo.Engine.Protocol' and name not in {'Features', 'Intelligence'}:
            errors.append(f'{project}: engine DTOs belong only to Features and Intelligence')
    for path in project.parent.rglob('*.cs'):
        if {'obj', 'bin'} & set(path.parts):
            continue
        text = path.read_text()
        read_owner = path.is_relative_to(ROOT / 'src/Corfedo.Features/Search') or path.is_relative_to(ROOT / 'src/Corfedo.Features/Search/Engine')
        if not read_owner:
            # Composition may register the connection pool and call adapter without acquiring or invoking a client.
            source = re.sub(r'//[^\n]*|/\*.*?\*/|@"(?:""|[^"])*"|"(?:\\.|[^"\\])*"', '', text, flags=re.S)
            uses = re.sub(r'\bAddSingleton\s*<\s*(?:[\w.]+\.)?(?:EngineConnections|EngineSearchCall)\s*>\s*\(\s*\)', '', source)
            if re.search(r'\b(?:EngineQuery|EngineContent|EngineDiscovery)(?:Client)?\b|\b(?:EngineReadChannel|EngineConnections|EngineSearchCall)\b', uses) or re.search(
                r'\.\s*Channel\s*\.\s*(?:Query|Content|Discovery)\b|\.\s*(?:Query|Content|Discovery)\s*\.\s*(?:Search|Hydrate|ReadFile|ListTree|ListSymbols|ReadChunks|GetStats|Discover|Explain)(?:Async)?\s*\(', uses):
                errors.append(f'{path}: engine read clients belong only to Features/Search')
        source = re.sub(r'//[^\n]*|/\*.*?\*/', '', text, flags=re.S)
        product_access = path.is_relative_to(ROOT / 'src/Corfedo.Runtime/Authorization') or path.is_relative_to(ROOT / 'src/Corfedo.Features/Search/State')
        handler = name != 'Generators' and re.search(r'\b(?:class|record)\b[^{;]*\bI(?:Stream)?OperationHandler\s*<', source)
        management = path.name in {'ListClientConnectionsHandler.cs', 'RevokeClientConnectionHandler.cs', 'RemoveRepositoryFromClientConnections.cs',
                                  'ClientPolicyHandlers.cs', 'GetPersonalApiKeyPolicyHandler.cs', 'GetApiKeyPolicyHandler.cs', 'SetTenantApiKeyPolicyHandler.cs', 'SetMemberApiKeyPolicyHandler.cs',
                                  'ListServiceAccountsHandler.cs', 'CreateServiceAccountHandler.cs', 'ChangeServiceAccountHandler.cs', 'CreatePersonalApiKeyHandler.cs', 'CreateServiceAccountApiKeyHandler.cs',
                                  'ReplaceApiKeyPublicKeysHandler.cs', 'SetApiKeyNetworksHandler.cs', 'ListApiKeyRepositoryChoicesHandler.cs',
                                  'SignInConnectionReadHandlers.cs', 'OperatorApiKeys.cs', 'OperatorClientConnections.cs', 'OperatorServiceAccounts.cs'}
        # Membership suspension and removal call the shared credential mutations in their own transaction.
        mutation_source = source
        if path in {ROOT / 'src/Corfedo.Features/Access/ChangeMembershipHandler.cs', ROOT / 'src/Corfedo.Features/Access/Members/RemoveMemberHandler.cs'}:
            mutation_source = re.sub(r'using Corfedo\.Identity\.ApiKeys;|using Corfedo\.Identity\.ClientConnections;|using OpenIddict\.Abstractions;', '', source)
        # Identity's admission, setup and sign-in folders mix credential code with evaluation helpers that product handlers may use, so those folders are matched by type.
        credential_reads = (r'identity\.sessions\b|oauth\.(?:tokens|authorizations)\b|Corfedo\.Identity\.(?:OAuth|Sessions|ApiKeys|ServiceAccounts|ClientConnections)\b'
                            r'|\b(?:BrowserAdmissionEvidence|SetupSessionStore|SetupSessionAuthority|OidcAuthentication|ExternalAuthentication|AuthenticateExternalIdentity'
                            r'|OidcTrustConfiguration|SignInConnectionTrust|SignInConnectionTrustSource|SignInSchemeKind|SignInSchemeRegistry|SignInSchemeSource'
                            r'|SignInSchemeOptions|TestStateFormat|TenantSignInPolicy|TenantSignInPolicySource|AllowedSignInConnection)\b'
                            r'|\bOpenIddict\w*\b|\bAuthenticationSessions?\b')
        if (product_access or handler and not management) and re.search(credential_reads, mutation_source):
            errors.append(f'{path}: product authorization/handlers cannot read credential state')
        if (product_access or handler and not management) and re.search(r'\b(?:ClientConnections?|ValidAuthorizationIds)\b|oauth\.client_connections\b', mutation_source):
            errors.append(f'{path}: Gateway authorization cannot read OAuth connection/approval state')
        if handler and re.search(r'\b(?:InvocationContext|InvocationAuthority|InvocationChannel|CurrentAuthorization)\b', source):
            errors.append(f'{path}: handlers use application access and current actor only')
        channel_owner = name in {'Channel.Web', 'Channel.Api', 'Channel.Mcp', 'Channel.Integrations', 'Identity', 'Host', 'Client', 'Contracts'}
        # Audit summaries read the recorded channel of an audit row back into the read model; they decide nothing by channel.
        provenance_owner = path.name in {'WorkloadTrust.cs', 'GatewayReadCompleted.cs', 'RunProvenance.cs', 'AuditSource.cs', 'AuditEventSummaries.cs'}
        if not channel_owner and not provenance_owner and re.search(r'\bInvocationChannel\b', source):
            errors.append(f'{path}: channel decisions belong to admission or provenance recording')
        if re.search(r'\brecord\s+(?:class\s+|struct\s+)?\w+(?:<[^>]+>)?\s*\(', text):
            errors.append(f'{path}: positional handwritten record')
        # The tool JSON adapter passes schemas and the SDK's raw arguments through unread: it hands the schemas Corfedo.Tools generates
        # to the SDK's InputSchema and serializes the SDK's argument dictionary into the string the shared binder parses.
        tool_json = path == ROOT / 'src/Corfedo.Channel.Mcp/Tools/ToolJson.cs'
        if name == 'Channel.Mcp' and (re.search(r'Corfedo\.Channel\.Api', source) or not tool_json and re.search(
                r'\b(?:JsonElement|JsonNode|JsonDocument|SerializeToElement|SerializeToNode|InputSchema|GetRawText)\b', source)):
            errors.append(f'{path}: MCP owns typed models and must not inspect or construct JSON/schema payloads')
# The build reads no sibling engine checkout.
for path in [ROOT / 'Dockerfile', ROOT / 'NuGet.Config', ROOT / 'Corfedo.slnx']:
    if re.search(r'\.\./.*corfedo-search', path.read_text()):
        errors.append(f'{path}: sibling repository build dependency')
# AI reads no integration state: no channels schema in SQL, no channels entity types and no channels DbSets. The integrations channel
# checks its credential before invoking AI, and AI learns of revocations from integration events.
channel_sets = re.findall(r'DbSet<\w+>\s+(\w+)', (ROOT / 'src/Corfedo.Data/Context/CorfedoDbContext.Integrations.cs').read_text())
channel_state = re.compile(r'\bchannels\.\w|\bCorfedo\.Data\.Entities\.Integrations\b|\.(?:' + '|'.join(channel_sets) + r')\b')
# Jobs never start, retry or execute agent runs or instances and never supply a run's input; AI Executor owns every attempt on its own lease
# source. A job may make a deadline transition (a run or a wait past its deadline), which leaves a waiting instance due on that lease source for
# the executor to continue. AI runs only periodic maintenance as jobs (purges, retention, deadline expiry), registered with AddPeriodicJob, and
# subscriptions to other areas' events, registered with AddSubscription; it requests no job.
for path in (ROOT / 'src').rglob('*.cs'):
    if {'obj', 'bin'} & set(path.parts):
        continue
    source = re.sub(r'//[^\n]*|/\*.*?\*/', '', path.read_text(), flags=re.S)
    # Any name that starts, retries or executes a run, an instance or a script (StartAgentRunRequest, RetryAgentRunRequest, RunAgentScriptRequest,
    # ClaimAgentInstance, AgentRunWork, CommitAgentWrites, AdmitModelCall), any wait name but the deadline expiry, and the caller's input
    # (SubmitClientToolResultsRequest). Reads and cancellation (Get, List, Watch, Cancel) and the deadline expiries the maintenance job runs
    # (ExpireAgentRun, ExpireAgentWait) are not lifecycle starts.
    if re.search(r'\bIJobHandler\s*<|\bAdd(?:Periodic)?Job\s*<', source) and re.search(
            r'\b(?!(?:Get|List|Watch|Cancel)\w*\b|ExpireAgent(?:Run|Wait)\b)\w*(?:AgentRun|AgentInstance|AgentScript|AgentWait|ExecuteAgent|RunAgent)\w*'
            r'|\b(?:SubmitClientToolResults|CommitAgentWrites|AdmitModelCall)\w*', source):
        errors.append(f'{path}: jobs cannot schedule agent run lifecycle')
    if path.is_relative_to(ROOT / 'src/Corfedo.Ai') and re.search(
            r'\b(?:JobOperations|RequestManyAsync|AddJob|AddJobDefinition|ForTenant|ForRepository)\b', source):
        errors.append(f'{path}: AI runs only periodic maintenance jobs and event subscriptions and requests none')
    # AI API operations never run inference: only the executor and its host composition use the execution namespace.
    if (path.is_relative_to(ROOT / 'src/Corfedo.Ai') and not path.is_relative_to(ROOT / 'src/Corfedo.Ai/Execution')
            and re.search(r'\bCorfedo\.Ai\.Execution\b', source)):
        errors.append(f'{path}: AI API code cannot use the agent executor')
    if path.is_relative_to(ROOT / 'src/Corfedo.Ai') and channel_state.search(source):
        errors.append(f'{path}: AI code cannot read integration state')


def sources(directory):
    """The C# files of a directory with comments removed."""
    for path in sorted(directory.rglob('*.cs')):
        if not {'obj', 'bin'} & set(path.parts):
            yield path, COMMENTS.sub('', path.read_text())


# Host is process composition: background services, handlers, gRPC services and endpoint classes belong to the areas.
host = ROOT / 'src/Corfedo.Host'
for path, source in sources(host):
    if path.is_relative_to(host / 'Internal/Generated'):
        continue
    if any(match != 'CertificateExpiry' for match in HOSTED_SERVICE.findall(source)):
        errors.append(f'{path}: Host composes background services and declares none besides CertificateExpiry')
    if OPERATION_HANDLER.search(source):
        errors.append(f'{path}: Host declares no operation handler')
    if GRPC_SERVICE.search(source):
        errors.append(f'{path}: Host declares no gRPC service')
    if path.relative_to(host).as_posix() not in HOST_ENDPOINT_FILES and MAP_DECLARATION.search(source):
        errors.append(f'{path}: Host declares no endpoint mapping besides OperationEndpoint and the listeners')

# Runtime is infrastructure only: its concern folders, no handlers or endpoints, and the allow-listed options.
runtime = ROOT / 'src/Corfedo.Runtime'
runtime_sources = list(sources(runtime))
runtime_types = {name for _, source in runtime_sources for name in re.findall(r'\b(?:class|record|struct|interface|enum)\s+(\w+)', source)}
for path, source in runtime_sources:
    parts = path.relative_to(runtime).parts
    if len(parts) == 1 or parts[0] not in RUNTIME_CONCERNS:
        errors.append(f'{path}: Runtime code lives in a concern folder ({", ".join(sorted(RUNTIME_CONCERNS))})')
    if OPERATION_HANDLER.search(source):
        errors.append(f'{path}: Runtime declares no operation handler')
    if MAP_DECLARATION.search(source) or MAP_CALL.search(source):
        errors.append(f'{path}: Runtime maps no endpoints')
    options = set(re.findall(r'\b(?<!static )(?:class|record|struct)\s+(\w+Options)\b', source))
    options |= {name for name in re.findall(r'\b(?:AddBoundOptions|AddOptions|Configure|Get)\s*<\s*(?:[\w.]+\.)?(\w+)\s*>', source)
                if name in runtime_types}
    for name in sorted(options - RUNTIME_OPTIONS):
        errors.append(f'{path}: Runtime options type {name} is not in the Runtime options allow-list')

# Connection pools are created only by DatabasePools; migration and host commands open one-shot connections, which are not pools.
pool_owner = ROOT / 'src/Corfedo.Runtime/Persistence/DatabasePools.cs'
one_shot = [ROOT / 'src/Corfedo.Runtime/Persistence/SchemaMigration.cs', ROOT / 'src/Corfedo.Host/Commands']
data_source = re.compile(r'\bNpgsqlDataSource\.Create\s*\(|\bnew\s+NpgsqlDataSourceBuilder\b')
for path, source in sources(ROOT / 'src'):
    code = COMMENTS_AND_STRINGS.sub('', re.sub(r'("{3,})[\s\S]*?\1', '', source))
    if data_source.search(code) and path != pool_owner and not any(path == place or path.is_relative_to(place) for place in one_shot):
        errors.append(f'{path}: connection pools are created only by DatabasePools')

# An area does not subscribe to its own events: no file of an area that declares a subscription to a topic publishes
# that topic. Areas are the Features folders and the area projects, keyed as the subscription list keys them.
def event_area(path):
    relative = path.relative_to(ROOT / 'src')
    project = relative.parts[0].removeprefix('Corfedo.')
    if project == 'Features':
        return relative.parts[1].lower() if len(relative.parts) > 2 and relative.parts[1] not in FEATURE_HELPERS else None
    return {'Channel.Integrations': 'integration_delivery', 'Identity': 'identity', 'Intelligence': 'intelligence', 'Ai': 'ai'}.get(project)


event_files = [(event_area(path), path, COMMENTS_AND_STRINGS.sub('', source)) for path, source in sources(ROOT / 'src')]
subscribed = {}
for area, _, code in event_files:
    for topic in re.findall(r'\[\s*Subscription\s*\([^)]*\)\s*\][^;=]*\bJobDefinition\s*<\s*(?:[\w.]+\.)?(\w+)\s*>', code):
        subscribed.setdefault(area, set()).add(topic)
for area, path, code in event_files:
    if area is None or not re.search(r'\.\s*PublishAsync\s*\(', code):
        continue
    for topic in sorted(topic for topic in subscribed.get(area, ()) if re.search(rf'\b{topic}\b', code)):
        errors.append(f'{path}: the {area} area publishes {topic}, which it subscribes to')

# Areas of the Features layer use each other only along the listed edges.
features = ROOT / 'src/Corfedo.Features'
area_files = [(path.relative_to(features).parts[0], path, source) for path, source in sources(features) if len(path.relative_to(features).parts) > 1]
area_files += [('Intelligence', path, source) for path, source in sources(ROOT / 'src/Corfedo.Intelligence')]
area_types = {}
for area, _, source in area_files:
    area_types.setdefault(area, set()).update(re.findall(r'\b(?:class|record|struct|interface|enum)\s+(\w+)', source))
allowed_edges = {(origin, target) for origins, targets in FEATURE_EDGES for origin in origins for target in targets}
for area, path, source in area_files:
    if area in FEATURE_HELPERS:
        continue
    code = COMMENTS_AND_STRINGS.sub('', source)
    for target in sorted(set(re.findall(r'\bCorfedo\.Features\.(\w+)\b', code)) - {area} - FEATURE_HELPERS):
        if (area, target) not in allowed_edges:
            types = sorted(name for name in area_types.get(target, set()) if re.search(rf'\b{name}\b', code))
            errors.append(f'{path}: area {area} uses {target} ({", ".join(types) or "namespace only"}), an edge the area table does not list')

# Sources owns the forge presence of repositories: only RepositoryForgePresence writes the links' missing marks and GoneSince, links
# are written only in Sources, and a file that writes links or marks derives GoneSince in the same code.
presence = ROOT / 'src/Corfedo.Features/Sources/RepositoryForgePresence.cs'
presence_fields = re.compile(r'\.MissingSince\s*=(?!=)|"(?:GoneSince|MissingSince)"\s*=(?!=)|SetProperty\(\s*\w+\s*=>\s*\w+\.(?:GoneSince|MissingSince)\b')
link_writes = re.compile(r'\bRepositoryConnections\b[^;]*?\.(?:Add|AddRange|Remove|RemoveRange|ExecuteDelete|ExecuteDeleteAsync|ExecuteUpdate|ExecuteUpdateAsync)\s*\('
                         r'|\b(?:INSERT\s+INTO|UPDATE|DELETE\s+FROM)\s+catalog\.repository_connections\b|\bRepositoryForgePresence\.(?:Observe|Listed)\b')
for path, source in sources(ROOT / 'src'):
    if path == presence or path.is_relative_to(ROOT / 'src/Corfedo.Data/Migrations'):
        continue
    if presence_fields.search(source):
        errors.append(f'{path}: only RepositoryForgePresence writes missing marks and GoneSince')
    if link_writes.search(source):
        if not path.is_relative_to(ROOT / 'src/Corfedo.Features/Sources'):
            errors.append(f'{path}: repository connection links are written only in Sources')
        elif 'RepositoryForgePresence.UpdateAsync' not in source:
            errors.append(f'{path}: a writer of repository connection links derives GoneSince with RepositoryForgePresence.UpdateAsync')

# A unit of work gets its database scope only from a Runtime entry point (the Execution context rule). Every file that
# names a scope kind, builds a scope or a context, or uses the read context factory is listed by its category: the entry points, the
# migration entry point, read-only loaders, which write nothing, and credential stores. Only the migration entry point names the
# migration access kind. Corfedo.Data defines the scopes and is not a caller.
SCOPE_USE = re.compile(r'\bDatabaseAccessKind\.\w|\bnew\s+DatabaseAccessScope\b|\bnew\s+CorfedoDbContext\s*\(|\bIDbContextFactory\s*<\s*CorfedoDbContext\s*>'
                       r'|\bReadContextFactory\b')
SCOPE_ENTRY_POINTS = {'src/Corfedo.Runtime/Execution/InvocationContext.cs'}
SCOPE_MIGRATION = {'src/Corfedo.Runtime/Persistence/SchemaMigration.cs'}
SCOPE_READ_ONLY = {
    'src/Corfedo.Channel.Integrations/Installations/IntegrationCredentials.cs', 'src/Corfedo.Features/Integrations/Slack/SlackVerificationApps.cs',
    'src/Corfedo.Features/Integrations/Teams/TeamsVerificationApps.cs', 'src/Corfedo.Channel.Integrations/Teams/Credentials/TeamsAppCredentialSource.cs',
    'src/Corfedo.Features/Access/Scim/Endpoint/ScimVerificationDirectories.cs',
    'src/Corfedo.Features/Search/Composition/GatewaySearch.cs', 'src/Corfedo.Features/Search/State/ReadContextFactory.cs',
    'src/Corfedo.Features/Search/State/NodeStore.cs', 'src/Corfedo.Features/Search/State/RoutingStore.cs',
    'src/Corfedo.Features/Search/State/TenantAuthorizationSource.cs', 'src/Corfedo.Features/Search/State/TenantRoutingCapture.cs',
    'src/Corfedo.Features/Settings/TenantSettings.cs', 'src/Corfedo.Identity/NetworkPolicies/TenantNetworkPolicySource.cs',
    'src/Corfedo.Identity/OAuth/Validation/ClientConnectionSource.cs', 'src/Corfedo.Identity/Sessions/BrowserSessionSource.cs',
    'src/Corfedo.Identity/Sessions/BrowserTicketSource.cs', 'src/Corfedo.Identity/SignIn/SignInConnectionTrustSource.cs',
    'src/Corfedo.Identity/SignIn/TenantSignInPolicySource.cs', 'src/Corfedo.Runtime/Hosting/WorkspaceHosts.cs',
    'src/Corfedo.Runtime/Persistence/Storage/SharedStorageBinding.cs', 'src/Corfedo.Host/Commands/ContractSnapshotCommand.cs'}
SCOPE_CREDENTIAL_STORES = {
    'src/Corfedo.Identity/Sessions/AuthenticationSessions.cs', 'src/Corfedo.Identity/Setup/SetupSessionStore.cs',
    'src/Corfedo.Identity/Sessions/PostgresBrowserTickets.cs', 'src/Corfedo.Identity/Sessions/SharedDataProtection.cs'}
IDENTITY_SCOPE_CALLERS = {
    'src/Corfedo.Identity/Admission/ChannelAdmissionMiddleware.cs', 'src/Corfedo.Identity/OAuth/OAuthServices.cs',
    'src/Corfedo.Identity/OAuth/Issuer/OAuthMaintenance.cs'}
scope_listed = SCOPE_ENTRY_POINTS | SCOPE_MIGRATION | SCOPE_READ_ONLY | SCOPE_CREDENTIAL_STORES
# A read snapshot is a repeatable-read transaction; any other transaction or write statement is a write.
scope_writes = re.compile(r'\bSaveChanges(?:Async)?\b|\bExecuteSql\w*\b|\bExecute(?:Update|Delete)(?:Async)?\b'
                          r'|\bBeginTransaction(?:Async)?\s*\((?![^;]*IsolationLevel\.RepeatableRead)')
for path, source in sources(ROOT / 'src'):
    relative = path.relative_to(ROOT).as_posix()
    if relative.startswith('src/Corfedo.Data/'):
        continue
    code = COMMENTS_AND_STRINGS.sub('', source)
    if SCOPE_USE.search(code) and relative not in scope_listed:
        errors.append(f'{path}: database scope comes from a Runtime entry point; this file is in no Execution context category')
    if relative in SCOPE_READ_ONLY and scope_writes.search(code):
        errors.append(f'{path}: a read-only loader writes nothing')
    if re.search(r'\bDatabaseAccessKind\.Migration\b', code) and relative not in SCOPE_MIGRATION:
        errors.append(f'{path}: only the migration entry point names DatabaseAccessKind.Migration')
    if re.search(r'\bIdentityOperationScope\.Begin\b', code) and relative not in IDENTITY_SCOPE_CALLERS:
        errors.append(f'{path}: IdentityOperationScope is begun only by admission, the OAuth pipeline and OAuth maintenance')
# A listed file that no longer names a scope or begins an Identity scope leaves its list.
for listed in sorted(scope_listed | IDENTITY_SCOPE_CALLERS):
    if not (ROOT / listed).is_file():
        errors.append(f'{listed}: listed in the Execution context check but missing')
        continue
    code = COMMENTS_AND_STRINGS.sub('', (ROOT / listed).read_text())
    if listed in scope_listed and not SCOPE_USE.search(code):
        errors.append(f'{listed}: listed in the Execution context check but names no database scope')
    if listed in IDENTITY_SCOPE_CALLERS and not re.search(r'\bIdentityOperationScope\.Begin\b', code):
        errors.append(f'{listed}: listed as an IdentityOperationScope caller but begins none')

# Only the operator command process hosts the Operator owner: OperatorCommand starts it through OperatorInvocation, and outside operation
# attributes the role is named only there and in the role set, so no serving process registers or hosts Operator handlers.
OPERATOR_ROLE = re.compile(r'\b(?:PlatformRole|RoleSet)\.Operator\b')
OPERATOR_ATTRIBUTE = re.compile(r'\[\s*Operation\s*\([^\]]*\)\s*\]')
OPERATOR_START = re.compile(r'\bOperatorInvocation\.StartAsync\b')
OPERATOR_ROLE_USERS = {
    'src/Corfedo.Contracts/Execution/Operations.cs', 'src/Corfedo.Runtime/Execution/OperatorInvocation.cs', 'src/Corfedo.Host/Commands/OperatorCommand.cs'}
OPERATOR_STARTERS = {'src/Corfedo.Host/Commands/OperatorCommand.cs'}
for path, source in sources(ROOT / 'src'):
    relative = path.relative_to(ROOT).as_posix()
    code = OPERATOR_ATTRIBUTE.sub('', COMMENTS_AND_STRINGS.sub('', source))
    if OPERATOR_ROLE.search(code) and relative not in OPERATOR_ROLE_USERS:
        errors.append(f'{path}: only the operator command process names the Operator role outside operation attributes')
    if OPERATOR_START.search(code) and relative not in OPERATOR_STARTERS:
        errors.append(f'{path}: only OperatorCommand starts the operator process')
for listed in sorted(OPERATOR_ROLE_USERS | OPERATOR_STARTERS):
    code = OPERATOR_ATTRIBUTE.sub('', COMMENTS_AND_STRINGS.sub('', (ROOT / listed).read_text())) if (ROOT / listed).is_file() else None
    if code is None or (listed in OPERATOR_ROLE_USERS and not OPERATOR_ROLE.search(code)) \
            or (listed in OPERATOR_STARTERS and not OPERATOR_START.search(code)):
        errors.append(f'{listed}: listed in the Operator check but missing or no longer naming the role or starting the process')

if errors:
    raise SystemExit('\n'.join(sorted(error.replace(f'{ROOT}/', '') for error in errors)))
print('Dependency directions, area boundaries, protocol ownership and record style passed.')
