using System.Net;

namespace Moculi;

/// <summary>Moculi refused or could not take a request. Thrown only by awaited calls, never by logging.</summary>
public class MoculiException : Exception
{
    /// <summary>The HTTP status Moculi answered, or null when it could not be reached.</summary>
    public HttpStatusCode? StatusCode { get; }

    /// <summary>Creates the exception.</summary>
    public MoculiException(string message, HttpStatusCode? statusCode = null, Exception? inner = null)
        : base(message, inner) => StatusCode = statusCode;
}

/// <summary>401: the API key is missing, unknown or revoked. Create a key under Settings, Environments and keys.</summary>
public sealed class MoculiAuthException : MoculiException
{
    /// <summary>Creates the exception.</summary>
    public MoculiAuthException(string message) : base(message, HttpStatusCode.Unauthorized) { }
}

/// <summary>429 or 503: too many requests, or Moculi is busy. Try again after <see cref="RetryAfter"/>.</summary>
public sealed class MoculiRateLimitedException : MoculiException
{
    /// <summary>How long Moculi asked to wait.</summary>
    public TimeSpan RetryAfter { get; }

    /// <summary>Creates the exception.</summary>
    public MoculiRateLimitedException(string message, HttpStatusCode status, TimeSpan retryAfter)
        : base(message, status) => RetryAfter = retryAfter;
}

/// <summary>400, 403 or 413: the request itself is wrong. Sending it again won't help.</summary>
public sealed class MoculiValidationException : MoculiException
{
    /// <summary>Creates the exception.</summary>
    public MoculiValidationException(string message, HttpStatusCode status) : base(message, status) { }
}

/// <summary>Moculi could not be reached, timed out or answered 5xx. Worth trying again later.</summary>
public sealed class MoculiUnavailableException : MoculiException
{
    /// <summary>Creates the exception.</summary>
    public MoculiUnavailableException(string message, HttpStatusCode? status = null, Exception? inner = null)
        : base(message, status, inner) { }
}
