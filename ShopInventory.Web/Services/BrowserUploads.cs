using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http.Features;

namespace ShopInventory.Web.Services;

/// <summary>A chosen file that could not be fetched from the browser. The message is for the person who chose it.</summary>
public sealed class BrowserUploadException(string message) : IOException(message);

/// <summary>
/// Fetches chosen files from the browser as ordinary requests.
/// </summary>
/// <remarks>
/// <para>
/// Blazor's own file input sends a file over the page's live connection. A phone drops that connection
/// whenever its signal dips or its screen locks: the half-sent file was lost, and the page with it ("An
/// unhandled error has occurred"). A request of its own can simply be sent again.
/// </para>
/// <para>
/// The page asks its browser for a file by a ticket, and the browser posts the file to that ticket. The
/// ticket is the permission: 256 random bits, told only to the browser that has the file, good for a file of
/// the stated size and only while the page waits. So the request needs no sign-in, which could have run out
/// while the page stood open.
/// </para>
/// </remarks>
public sealed class BrowserUploads(ILogger<BrowserUploads> logger)
{
    public const string PathPrefix = "/upload/";

    private readonly ConcurrentDictionary<string, Awaited> _awaited = new();

    /// <summary>How long to wait before asking again. The browser starts over if the last request failed.</summary>
    public TimeSpan AskAgainAfter { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a request may bring nothing before the browser is told to drop it and start another.</summary>
    public TimeSpan RestartAfter { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long nothing at all may arrive before the upload fails.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Asks the browser to send a file: the ticket, and whether to drop the request it has going.</summary>
    /// <returns>What browser-upload.js answered, or null when the browser could not be reached just now.</returns>
    public delegate Task<string?> Ask(string ticket, bool restart, CancellationToken cancellationToken);

    /// <summary>Waits for the whole of a file, asking for it until it arrives.</summary>
    public async Task<byte[]> ReceiveAsync(long size, Ask ask, CancellationToken cancellationToken = default)
    {
        if (size == 0)
        {
            return [];
        }

        var ticket = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var awaited = new Awaited(size);
        _awaited[ticket] = awaited;

        try
        {
            var startedAt = Stopwatch.GetTimestamp();
            while (true)
            {
                var restart = Stopwatch.GetElapsedTime(Math.Max(startedAt, awaited.HeardAt)) > RestartAfter;
                if (restart)
                {
                    startedAt = Stopwatch.GetTimestamp();
                }

                var answer = await ask(ticket, restart, cancellationToken);
                if (!awaited.Content.Task.IsCompleted)
                {
                    ThrowIfRefused(answer);
                    await Task.WhenAny(awaited.Content.Task, Task.Delay(AskAgainAfter, cancellationToken));
                    cancellationToken.ThrowIfCancellationRequested();
                }

                if (awaited.Content.Task.IsCompleted)
                {
                    return await awaited.Content.Task;
                }

                if (Stopwatch.GetElapsedTime(awaited.HeardAt) > GiveUpAfter)
                {
                    throw new BrowserUploadException("the connection was lost before the file arrived");
                }
            }
        }
        finally
        {
            _awaited.TryRemove(ticket, out _);
        }
    }

    /// <summary>The request that brings a file.</summary>
    public async Task<IResult> AcceptAsync(string ticket, HttpContext context)
    {
        if (!_awaited.TryGetValue(ticket, out var awaited))
        {
            return Results.NotFound();
        }

        if (context.Request.ContentLength != awaited.Size)
        {
            return Results.BadRequest();
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = awaited.Size;
        }

        // Kept to itself until it is whole, so a request that breaks off leaves nothing to undo.
        var content = new byte[awaited.Size];
        try
        {
            for (var read = 0; read < content.Length;)
            {
                var count = await context.Request.Body.ReadAsync(content.AsMemory(read), context.RequestAborted);
                if (count == 0)
                {
                    return Results.BadRequest();
                }

                read += count;
                awaited.Hear();
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            logger.LogInformation("An upload of {Size} bytes broke off; the browser is asked for it again", awaited.Size);
            return Results.BadRequest();
        }

        awaited.Content.TrySetResult(content);
        return Results.NoContent();
    }

    private static void ThrowIfRefused(string? answer)
    {
        var reason = answer switch
        {
            "missing" => "the page no longer has the file, choose it again",
            "unreadable" => "this device could not read the file, choose it again",
            // The ticket is known here, so the browser was answered by another copy of the site.
            "gone" => "the site has been updated since this page was opened, reload the page",
            _ => null
        };

        if (reason is not null)
        {
            throw new BrowserUploadException(reason);
        }
    }

    private sealed class Awaited(long size)
    {
        private long _heardAt = Stopwatch.GetTimestamp();

        public long Size => size;

        public long HeardAt => Volatile.Read(ref _heardAt);

        public TaskCompletionSource<byte[]> Content { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hear() => Volatile.Write(ref _heardAt, Stopwatch.GetTimestamp());
    }
}
