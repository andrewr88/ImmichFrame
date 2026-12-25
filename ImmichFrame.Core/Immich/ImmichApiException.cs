using ImmichFrame.Core.Exceptions;
using ImmichFrame.Core.Helpers;

namespace ImmichFrame.Core.Immich;

/// <summary>A call to the Immich API failed: a non-success status code or an unusable response.</summary>
public class ImmichApiException(
    string operation,
    int statusCode,
    string? response,
    string? message = null,
    Exception? innerException = null)
    : ImmichFrameException(message ?? $"Immich returned HTTP {statusCode} for {operation}.", innerException)
{
    private const int LoggedResponseLength = 512;

    public int StatusCode { get; } = statusCode;

    /// <summary>
    /// The response body, if Immich sent one. Not in <see cref="Exception.Message"/>, which goes
    /// further than the log and must not carry whatever a server chose to answer with it.
    /// </summary>
    public string? Response { get; } = response;

    /// <summary>
    /// With the start of <see cref="Response"/>, as this is what a logger writes. The status alone does
    /// not tell an operator which permission their API key lacks, or what Immich found wrong with a
    /// request; its answer does.
    /// </summary>
    public override string ToString()
    {
        if (string.IsNullOrWhiteSpace(Response))
        {
            return base.ToString();
        }

        var start = Response.Length > LoggedResponseLength ? Response[..LoggedResponseLength] : Response;
        return $"{base.ToString()}{Environment.NewLine}Immich answered: {start.SanitizeString()}";
    }
}
