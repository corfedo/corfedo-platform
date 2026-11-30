namespace Corfedo.Contracts.Authorization;

[Flags]
public enum RepositoryPermissions : ulong
{
    None = 0,
    MetadataRead = 1UL << 0,
    CodeRead = 1UL << 1,
    DependenciesRead = 1UL << 2,
    SecurityRead = 1UL << 3,
    SecurityWrite = 1UL << 4,
    IndexingRead = 1UL << 5,
    IndexingWrite = 1UL << 6,
    AdministrationRead = 1UL << 7,
    AdministrationWrite = 1UL << 8,
    ActiveAll = MetadataRead | CodeRead | DependenciesRead | SecurityRead | SecurityWrite | IndexingRead | IndexingWrite | AdministrationRead | AdministrationWrite
}
