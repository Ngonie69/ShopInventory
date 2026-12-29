using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using ShopInventory.Web.Services;

namespace ShopInventory.Tests;

/// <summary>
/// A chosen file comes to the page as a request of its own, which a phone can send again after its signal drops.
/// It used to come over the page's live connection, and a dropout lost the file and the page.
/// </summary>
public sealed class BrowserUploadsTests
{
    private static readonly byte[] Photo = [.. Enumerable.Range(0, 200_000).Select(i => (byte)i)];

    private readonly BrowserUploads _uploads = new(NullLogger<BrowserUploads>.Instance)
    {
        AskAgainAfter = TimeSpan.FromMilliseconds(20),
        RestartAfter = TimeSpan.FromSeconds(30),
        GiveUpAfter = TimeSpan.FromSeconds(30)
    };

    [Fact]
    public async Task The_page_gets_the_file_the_browser_posts()
    {
        var received = await _uploads.ReceiveAsync(Photo.Length, async (ticket, _, _) =>
        {
            Assert.Equal(StatusCodes.Status204NoContent, await PostAsync(ticket, new MemoryStream(Photo)));
            return "sending";
        });

        Assert.Equal(Photo, received);
    }

    [Fact]
    public async Task A_request_that_breaks_off_is_asked_for_again_and_leaves_nothing_behind()
    {
        var asked = 0;
        var received = await _uploads.ReceiveAsync(Photo.Length, async (ticket, _, _) =>
        {
            Stream body = ++asked == 1 ? new BreaksOff(Photo, after: 120_000) : new MemoryStream(Photo);
            var status = await PostAsync(ticket, body);
            Assert.Equal(asked == 1 ? StatusCodes.Status400BadRequest : StatusCodes.Status204NoContent, status);
            return "sending";
        });

        Assert.Equal(2, asked);
        Assert.Equal(Photo, received);
    }

    [Fact]
    public async Task The_page_keeps_asking_while_the_browser_cannot_be_reached()
    {
        var asked = 0;
        var received = await _uploads.ReceiveAsync(Photo.Length, async (ticket, _, _) =>
        {
            if (++asked < 4)
            {
                return null;
            }

            await PostAsync(ticket, new MemoryStream(Photo));
            return "sending";
        });

        Assert.Equal(4, asked);
        Assert.Equal(Photo, received);
    }

    [Fact]
    public async Task A_request_that_brings_nothing_is_started_over_and_given_up_in_the_end()
    {
        var uploads = new BrowserUploads(NullLogger<BrowserUploads>.Instance)
        {
            AskAgainAfter = TimeSpan.FromMilliseconds(20),
            RestartAfter = TimeSpan.FromMilliseconds(200),
            GiveUpAfter = TimeSpan.FromMilliseconds(900)
        };
        var restarts = new List<bool>();

        var lost = await Assert.ThrowsAsync<BrowserUploadException>(() => uploads.ReceiveAsync(Photo.Length, (_, restart, _) =>
        {
            restarts.Add(restart);
            return Task.FromResult<string?>("sending");
        }));

        Assert.Contains("connection was lost", lost.Message);
        // Started over now and then, not at every question: a new request needs time to get going.
        Assert.False(restarts[0]);
        Assert.InRange(restarts.Count(restart => restart), 1, 4);
    }

    [Theory]
    [InlineData("missing", "choose it again")]
    [InlineData("unreadable", "could not read the file")]
    [InlineData("gone", "reload the page")]
    public async Task A_file_the_browser_cannot_send_fails_at_once_and_says_what_to_do(string answer, string expected)
    {
        var refused = await Assert.ThrowsAsync<BrowserUploadException>(
            () => _uploads.ReceiveAsync(Photo.Length, (_, _, _) => Task.FromResult<string?>(answer)));

        Assert.Contains(expected, refused.Message);
    }

    [Fact]
    public async Task A_ticket_takes_only_the_file_it_was_given_for_and_only_while_the_page_waits()
    {
        string? used = null;
        await _uploads.ReceiveAsync(Photo.Length, async (ticket, _, _) =>
        {
            used = ticket;
            Assert.Equal(StatusCodes.Status400BadRequest, await PostAsync(ticket, new MemoryStream(Photo[..100])));
            Assert.Equal(StatusCodes.Status404NotFound, await PostAsync(new string('0', 64), new MemoryStream(Photo)));
            await PostAsync(ticket, new MemoryStream(Photo));
            return "sending";
        });

        Assert.Equal(64, used!.Length);
        Assert.Equal(StatusCodes.Status404NotFound, await PostAsync(used, new MemoryStream(Photo)));
    }

    [Fact]
    public async Task The_file_is_fetched_at_the_first_read_and_only_once()
    {
        var fetched = 0;
        await using var stream = new BrowserUploadStream(Photo.Length, _ =>
        {
            fetched++;
            return Task.FromResult(Photo);
        });
        Assert.Equal(0, fetched);
        Assert.Equal(Photo.Length, stream.Length);

        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.Equal(1, fetched);
        Assert.Equal(Photo, copy.ToArray());
    }

    [Fact]
    public void No_page_uses_Blazors_own_file_input()
    {
        var components = Path.GetFullPath(Path.Combine(ThisFolder(), "..", "ShopInventory.Web", "Components"));
        var pages = Directory.EnumerateFiles(components, "*.razor", SearchOption.AllDirectories)
            .ToDictionary(file => Path.GetFileName(file), File.ReadAllText);

        Assert.Empty(pages.Where(page => Regex.IsMatch(page.Value, @"<InputFile[\s/>]")).Select(page => page.Key));
        Assert.Contains("<UploadInput", pages["ProofOfDelivery.razor"]);
    }

    private async Task<int> PostAsync(string ticket, Stream body)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentLength = body.Length;
        context.Request.Body = body;
        var result = await _uploads.AcceptAsync(ticket, context);
        return Assert.IsAssignableFrom<IStatusCodeHttpResult>(result).StatusCode!.Value;
    }

    private static string ThisFolder([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    /// <summary>A request body whose sender goes away part of the way through.</summary>
    private sealed class BreaksOff(byte[] content, int after) : MemoryStream(content)
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position >= after
                ? throw new IOException("The client reset the request stream.")
                : await base.ReadAsync(buffer[..Math.Min(buffer.Length, 50_000)], cancellationToken);
    }
}
