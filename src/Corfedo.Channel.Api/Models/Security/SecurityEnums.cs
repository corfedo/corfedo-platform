namespace Corfedo.Channel.Api;

// NotCalculated has no usable score; Unknown names no severity at all.
public enum SecuritySeverity { None, Low, Medium, High, Critical, NotCalculated, Unknown }

public enum SecurityFindingState { Open, Uncertain, Dismissed, Resolved }

// What the finding matched: an installed version, the version a declaration names, an action tag, or a declared range.
public enum SecurityFindingOrigin { Installed, Declared, ActionTag, DeclaredRange }

public enum SecurityClassification { Vulnerability, Malware, Withdrawn }

// DeclaredRange: every version a declared range admits is affected.
public enum SecurityMatchKind { ListedVersion, Range, DeclaredVersion, ActionReleaseTag, ActionMovingTag, DeclaredRange }

// DeclaredVersion: a declared version is affected, but no lockfile records the version the build uses. ConditionalRange: every
// version a declared range admits is affected, but the declaration is conditional or its range is supplied from elsewhere.
public enum SecurityUncertainReason { InstalledVersionInvalid, AdvisoryBoundInvalid, DeclaredVersion, MovingTag, ConditionalRange }

// Build: a newer indexed commit no longer uses an affected version. Recheck: checking the indexed code again found no affected version.
public enum SecurityResolution { Build, AdvisoryChanged, AdvisoryWithdrawn, Recheck }

public enum SecurityDismissalReason { FalsePositive, NotUsed, RiskAccepted }

public enum SecurityFindingSort { Severity, Newest, Repository }

// Whether the repository's serving build has been checked against the advisories, and what the check covered: no dependency files,
// dependency files without any checked dependency, GitHub Actions references only, or packages.
public enum RepositorySecurityState { NotIndexed, Disabled, Pending, Failed, NoDependencyFiles, NotChecked, ActionsOnly, Scanned }

public enum AdvisoryRangeKind { Semver, Ecosystem, Git }

public enum AdvisoryRangeEventKind { Introduced, Fixed, LastAffected, Limit }
