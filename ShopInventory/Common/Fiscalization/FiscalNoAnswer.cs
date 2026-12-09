namespace ShopInventory.Common.Fiscalization;

/// <summary>
/// Tells a request nobody answered apart from an answer the caller disliked.
/// </summary>
/// <remarks>
/// A document whose submission got no answer may still be filed by the next pass, so the passes that file
/// record nothing for it; a refusal is recorded. The rule was REVMax's and outlived it: the platform's client
/// fails the same way when the platform cannot be reached.
/// </remarks>
public static class FiscalNoAnswer
{
    /// <summary>
    /// True when <paramref name="exception"/>, or one it wraps, says the far end did not answer at all:
    /// a connection failure or a timeout, as opposed to an answer the caller disliked.
    /// </summary>
    public static bool IsNoAnswer(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: null } or TimeoutException)
                return true;

            if (current is TaskCanceledException { InnerException: TimeoutException })
                return true;
        }

        return false;
    }
}
