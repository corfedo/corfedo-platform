namespace Corfedo.Contracts.Authorization;

[Flags]
public enum TenantPermissions : ulong
{
    None = 0,
    MembersRead = 1UL << 0,
    MembersWrite = 1UL << 1,
    GroupsRead = 1UL << 2,
    GroupsWrite = 1UL << 3,
    // Bits 4 and 5 are reserved and never reused.
    SignInRead = 1UL << 6,
    SignInWrite = 1UL << 7,
    SettingsRead = 1UL << 8,
    SettingsWrite = 1UL << 9,
    SourcesRead = 1UL << 10,
    SourcesWrite = 1UL << 11,
    ClientApplicationsRead = 1UL << 12,
    ClientApplicationsWrite = 1UL << 13,
    ServiceAccountsRead = 1UL << 14,
    ServiceAccountsWrite = 1UL << 15,
    IntegrationsRead = 1UL << 16,
    IntegrationsWrite = 1UL << 17,
    AiInvoke = 1UL << 19,
    AiManage = 1UL << 20,
    AuditRead = 1UL << 21,
    UsageRead = 1UL << 22,
    SearchHistoryRead = 1UL << 23,
    SearchHistoryWrite = 1UL << 24,
    SavedContextsRead = 1UL << 25,
    SavedContextsWrite = 1UL << 26,
    ConversationsRead = 1UL << 27,
    ConversationsWrite = 1UL << 28,
    SearchDiagnosticsRead = 1UL << 29,
    AgentTracesRead = 1UL << 30,
    WorkspaceContextsWrite = 1UL << 31,
    DirectoryRead = 1UL << 32,
    ActiveAll = ServiceAccountsRead | ServiceAccountsWrite | MembersRead | MembersWrite | GroupsRead | GroupsWrite | SignInRead | SignInWrite | SettingsRead | SettingsWrite | SourcesRead | SourcesWrite | ClientApplicationsRead | ClientApplicationsWrite | SearchHistoryRead | SearchHistoryWrite | SearchDiagnosticsRead | AgentTracesRead
        | IntegrationsRead | IntegrationsWrite | AuditRead
        | AiInvoke | AiManage | ConversationsRead | ConversationsWrite | SavedContextsRead | SavedContextsWrite | WorkspaceContextsWrite | DirectoryRead
}
