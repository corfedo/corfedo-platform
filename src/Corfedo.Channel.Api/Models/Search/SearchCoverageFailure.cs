namespace Corfedo.Channel.Api;

public enum SearchCoverageFailure { None, Unavailable, Rejected, ResourceLimit, Deadline, Cancelled, Unauthorized, EngineFailure, InvalidContinuation, StaleSnapshot, ScopeChanged, NotIndexed }
