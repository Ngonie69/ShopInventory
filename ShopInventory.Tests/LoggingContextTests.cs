using System.Diagnostics;
using System.Net;
using System.Security.Claims;
using System.Text;
using FluentValidation;
using FluentValidation.Results;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;
using ShopInventory.Common.Logging;
using ShopInventory.Common.ProblemDetails;
using ShopInventory.Configuration;
using ShopInventory.Services.Fiscalisation;

namespace ShopInventory.Tests;

/// <summary>
/// The context a log line needs to be acted on: which request, which platform call, whose phone.
/// </summary>
/// <remarks>
/// Each case is something the 2026-11-30 log could not answer: no line carried the trace ID that error
/// responses tell callers to quote, the platform's own trace ID was dropped, and five refused van sales orders
/// could not be traced to a user or an app version.
/// </remarks>
public sealed class LoggingContextTests
{
    [Fact]
    public void A_line_written_inside_a_request_ends_with_its_trace_id()
    {
        using var request = new Activity("request").SetIdFormat(ActivityIdFormat.W3C).Start();

        var line = Render(logger => logger.Information("Retrieved {Count} invoices", 25));

        Assert.Contains("[INF] Retrieved 25 invoices [trace " + request.TraceId.ToHexString() + "]", line);
    }

    [Fact]
    public void A_line_written_outside_a_request_ends_as_before()
    {
        Assert.Null(Activity.Current);

        var line = Render(logger => logger.Warning("REVMax stopped answering"));

        Assert.EndsWith("[WRN] REVMax stopped answering" + Environment.NewLine, line);
    }

    [Fact]
    public async Task The_platforms_trace_id_is_kept_on_its_refusal()
    {
        const string problem =
            "{\"title\":\"SAP unavailable\",\"detail\":\"SAP could not be reached, so nothing was fiscalised.\","
            + "\"errorCode\":\"SapServiceLayerFailed\",\"traceId\":\"00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01\"}";
        var client = new FiscalisationApiClient(
            new HttpClient(new Answer(HttpStatusCode.BadGateway, problem)) { BaseAddress = new Uri("https://fiscal.example/") },
            Options.Create(new FiscalisationSettings
            {
                BaseUrl = "https://fiscal.example/",
                ApiKey = "key",
                DefaultDeviceId = 1,
                TransientRetryCount = 0
            }),
            NullLogger<FiscalisationApiClient>.Instance);

        var refusal = await Assert.ThrowsAsync<FiscalisationApiException>(
            () => client.CheckReceiptAsync(1, "824078", ReceiptType.FiscalInvoice));

        Assert.Equal("SapServiceLayerFailed", refusal.ErrorCode);
        Assert.Equal("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01", refusal.TraceId);
    }

    [Fact]
    public async Task A_refused_request_names_the_user_and_the_app_build_but_no_field_values()
    {
        var userId = Guid.NewGuid();
        var log = new CapturingLogger<ValidationExceptionHandler>();
        var handler = new ValidationExceptionHandler(
            log,
            StubProxy.For<IProblemDetailsService>((_, _) => ValueTask.FromResult(true)));

        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"))
        };
        context.Request.Method = "POST";
        context.Request.Path = "/api/vansales/sales-order";
        context.Request.Headers["X-App-Platform"] = "android";
        context.Request.Headers["X-App-Id"] = "vansales";
        context.Request.Headers["X-App-Version"] = "3.4.1";
        context.Request.Headers["X-Device-Model"] = "samsung SM-A075F";

        var refusal = new ValidationException(
        [
            new ValidationFailure("Request.ClientRequestId", "Client request ID is required.", attemptedValue: "secret-value")
        ]);

        Assert.True(await handler.TryHandleAsync(context, refusal, CancellationToken.None));

        var entry = Assert.Single(log.Entries);
        Assert.Equal(LogLevel.Information, entry.Level);
        Assert.Contains("Request.ClientRequestId", entry.Message);
        Assert.Contains(userId.ToString(), entry.Message);
        Assert.Contains("3.4.1", entry.Message);
        Assert.Contains("SM-A075F", entry.Message);
        Assert.DoesNotContain("secret-value", entry.Message);
    }

    /// <summary>One line, written through the enricher and laid out by the file sink's template.</summary>
    private static string Render(Action<Serilog.ILogger> write)
    {
        var sink = new Collect();
        using (var logger = new LoggerConfiguration()
                   .Enrich.With<TraceSuffixEnricher>()
                   .WriteTo.Sink(sink)
                   .CreateLogger())
        {
            write(logger);
        }

        using var output = new StringWriter();
        new MessageTemplateTextFormatter(TraceSuffixEnricher.OutputTemplate).Format(Assert.Single(sink.Events), output);
        return output.ToString();
    }

    private sealed class Collect : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class Answer(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/problem+json")
            });
    }
}
