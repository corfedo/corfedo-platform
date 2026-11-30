namespace Corfedo.Data.Entities.Identity;

// Values are append-only; 4 and 5 are reserved for knowledge bases.
public enum TenantRole { AccessManager = 0, RepositoryAdministrator = 1, RepositoryReader = 2, SecurityManager = 3, AiAdministrator = 6, AuditReader = 7, IntegrationAdministrator = 8 }
public enum BaseRepositoryRole { None = 0, Reader = 1 }
