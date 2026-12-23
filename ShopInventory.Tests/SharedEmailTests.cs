using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ShopInventory.Services;

namespace ShopInventory.Tests;

/// <summary>One email to To, CC and BCC, sent through a small SMTP server on this machine.</summary>
public sealed class SharedEmailTests
{
    [Fact]
    public async Task Everyone_is_on_the_one_message_and_BCC_is_not_written_in_it()
    {
        using var server = new SmtpStub();

        var missed = await SendAsync(server.Port);

        Assert.Empty(missed);
        Assert.Equal(["bcc@example.com", "cc@example.com", "to1@example.com", "to2@example.com"], server.Accepted.Order());
        var message = Assert.Single(server.Messages);
        Assert.Contains("To: to1@example.com, to2@example.com", message);
        Assert.Contains("Cc: cc@example.com", message);
        Assert.DoesNotContain("bcc", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("report.xlsx", message);
    }

    [Theory]
    [InlineData("cc@example.com")]
    [InlineData("to1@example.com", "bcc@example.com")]
    public async Task A_refused_address_is_returned_and_the_rest_still_get_it(params string[] refused)
    {
        using var server = new SmtpStub(refused);

        var missed = await SendAsync(server.Port);

        Assert.Equal(refused, missed);
        Assert.Single(server.Messages);
        Assert.Equal(4 - refused.Length, server.Accepted.Count);
    }

    [Fact]
    public async Task Everyone_is_returned_when_nothing_is_sent()
    {
        using var server = new SmtpStub("to1@example.com", "to2@example.com", "cc@example.com", "bcc@example.com");

        Assert.Equal(4, (await SendAsync(server.Port)).Count);
        Assert.Empty(server.Messages);
        Assert.Equal(4, (await SendAsync(server.Port, enabled: false)).Count);
    }

    private static Task<IReadOnlyList<string>> SendAsync(int port, bool enabled = true) =>
        new EmailService(
                Options.Create(new EmailSettings
                {
                    Enabled = enabled, SmtpServer = "127.0.0.1", SmtpPort = port, UseSsl = false, FromEmail = "from@example.com"
                }),
                null!,
                NullLogger<EmailService>.Instance)
            .SendSharedEmailAsync(
                ["to1@example.com", "to2@example.com"], ["cc@example.com"], ["bcc@example.com"], "Tracker", "<p>Hello</p>",
                [([1, 2, 3], "report.xlsx", "application/octet-stream")]);

    /// <summary>Accepts mail and keeps it, refusing the addresses it is told to.</summary>
    private sealed class SmtpStub : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly HashSet<string> _refused;

        public SmtpStub(params string[] refused)
        {
            _refused = [.. refused];
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = ServeAsync();
        }

        public int Port { get; }
        public List<string> Accepted { get; } = [];
        public List<string> Messages { get; } = [];

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    await TalkAsync(client.GetStream());
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or IOException)
            {
                // The test is over.
            }
        }

        private async Task TalkAsync(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 stub");

            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                {
                    var address = line[8..].Trim().Trim('<', '>');
                    var refuse = _refused.Contains(address);
                    if (!refuse)
                    {
                        Accepted.Add(address);
                    }

                    await writer.WriteLineAsync(refuse ? "550 no such mailbox" : "250 ok");
                }
                else if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 go on");
                    var message = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } text && text != ".")
                    {
                        message.AppendLine(text);
                    }

                    Messages.Add(message.ToString());
                    await writer.WriteLineAsync("250 ok");
                }
                else if (line == "QUIT")
                {
                    await writer.WriteLineAsync("221 bye");
                    return;
                }
                else
                {
                    await writer.WriteLineAsync("250 ok");
                }
            }
        }
    }
}
