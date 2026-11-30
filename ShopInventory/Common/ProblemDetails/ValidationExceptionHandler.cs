using FluentValidation;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using ShopInventory.Common.Security;
using ShopInventory.Features.AppVersion;

namespace ShopInventory.Common.ProblemDetails;

public sealed class ValidationExceptionHandler(
    ILogger<ValidationExceptionHandler> logger,
    IProblemDetailsService problemDetailsService) : IExceptionHandler
{
    public ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        if (exception is not ValidationException validationException)
        {
            return ValueTask.FromResult(false);
        }

        var failures = validationException.Errors
            .Where(failure => failure is not null)
            .ToList();

        var errors = failures
            .GroupBy(failure => NormalizeKey(failure.PropertyName))
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(failure => failure.ErrorMessage)
                    .Where(message => !string.IsNullOrWhiteSpace(message))
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

        var errorCodes = failures
            .Where(failure => !string.IsNullOrWhiteSpace(failure.ErrorCode))
            .GroupBy(failure => NormalizeKey(failure.PropertyName))
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(failure => failure.ErrorCode)
                    .Distinct(StringComparer.Ordinal)
                    .ToArray(),
                StringComparer.Ordinal);

        // Who sent it, and from which build, is what makes a refusal actionable: on 2026-11-30 five van
        // sales orders were refused for a missing client request ID, and the log could not say whose
        // phone or which app version sent them. Field names and header values only, never field values.
        var client = MobileClientRequest.FromHeaders(httpContext.Request.Headers);

        logger.LogInformation(
            "Validation failed for {Method} {Path} with {ErrorCount} error(s) on {Fields}. User {UserId}, app {AppId} {AppVersion} on {DeviceModel}.",
            SensitiveDataSanitizer.SanitizeIdentifierForLog(httpContext.Request.Method),
            SensitiveDataSanitizer.SanitizeIdentifierForLog(httpContext.Request.Path),
            failures.Count,
            SensitiveDataSanitizer.SanitizeForLog(string.Join(", ", errors.Keys)),
            UserClaimReader.GetUserId(httpContext.User)?.ToString() ?? "anonymous",
            SensitiveDataSanitizer.SanitizeIdentifierForLog(client.AppId ?? "-"),
            SensitiveDataSanitizer.SanitizeIdentifierForLog(client.Version ?? "-"),
            SensitiveDataSanitizer.SanitizeForLog(client.DeviceModel ?? "-"));

        var problemDetails = new ValidationProblemDetails(errors)
        {
            Status = StatusCodes.Status400BadRequest,
            Title = "One or more validation errors occurred.",
            Type = ProblemDetailsDefaults.GetType(StatusCodes.Status400BadRequest),
            Detail = "The request contains validation errors."
        };

        if (errorCodes.Count > 0)
        {
            problemDetails.Extensions["errorCodes"] = errorCodes;
        }

        return ProblemDetailsDefaults.WriteAsync(
            problemDetailsService,
            httpContext,
            exception,
            problemDetails,
            cancellationToken);
    }

    private static string NormalizeKey(string? propertyName)
        => string.IsNullOrWhiteSpace(propertyName) ? "request" : propertyName;
}
