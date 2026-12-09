namespace Moculi;

/// <summary>
/// A log's level, as Moculi numbers it. <see cref="Error"/> and <see cref="Fatal"/> are counted to
/// open incidents, and a single <see cref="Fatal"/> opens one at once.
/// </summary>
public enum MoculiLevel
{
    /// <summary>0: the finest detail.</summary>
    Trace = 0,
    /// <summary>1: detail for developers.</summary>
    Debug = 1,
    /// <summary>2: normal events (a request served, a job done).</summary>
    Info = 2,
    /// <summary>3: something unusual that did not fail, including a caller's mistake (4xx).</summary>
    Warn = 3,
    /// <summary>4: a real failure of this service. Counted for incidents.</summary>
    Error = 4,
    /// <summary>5: the service cannot go on. Opens an incident at once.</summary>
    Fatal = 5,
}

/// <summary>A service's health, sent with every heartbeat.</summary>
public enum MoculiStatus
{
    /// <summary>Healthy.</summary>
    Up,
    /// <summary>Partly working (a dependency is failing).</summary>
    Degraded,
    /// <summary>Cannot do its job. Opens an incident; not for a normal shutdown.</summary>
    Down,
    /// <summary>Not known.</summary>
    Unknown,
}
