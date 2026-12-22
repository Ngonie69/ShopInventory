using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using ShopInventory.Common.Security;
using ShopInventory.Configuration;
using ShopInventory.Features.VanSalesCustomerAuth;

namespace ShopInventory.Authentication;

/// <summary>
/// The two kinds of bearer token this API takes: a member of staff's, and a van sales customer's.
/// </summary>
/// <remarks>
/// They are signed with different keys for different audiences, so neither passes as the other. A request
/// under <c>/api/van-sales-customer</c> is read by the customer scheme and every other by the staff one,
/// which is what puts the customer on <c>HttpContext.User</c> in time for the rate limiter.
/// </remarks>
public static class ApiJwtBearer
{
    internal static readonly PathString CustomerPath = "/api/van-sales-customer";

    public static AuthenticationBuilder AddApiJwtBearer(this AuthenticationBuilder builder, JwtSettings jwt)
    {
        builder.AddJwtBearer(options =>
        {
            options.TokenValidationParameters = Parameters(
                jwt, jwt.Audience, new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SecretKey)));
            options.ForwardDefaultSelector = context =>
                context.Request.Path.StartsWithSegments(CustomerPath) ? AuthenticationSchemes.VanSalesCustomer : null;
            options.Events = new JwtBearerEvents
            {
                OnMessageReceived = context =>
                {
                    // A hub connection cannot always send a header. See HubAccessToken.
                    var token = HubAccessToken.FromQuery(context.Request.Path, context.Request.Query);
                    if (token is not null)
                    {
                        context.Token = token;
                    }

                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = LogFailure,
                OnTokenValidated = async context =>
                {
                    var accounts = context.HttpContext.RequestServices.GetRequiredService<IStaffAccountCheck>();
                    if (!await accounts.StillMatchesAsync(context.Principal!, context.HttpContext.RequestAborted))
                    {
                        // A 401, which every client answers by refreshing: an account whose roles changed
                        // gets a token with the new ones, and a disabled one gets nothing.
                        context.Fail("The account behind this token was disabled or its roles have changed.");
                    }
                }
            };
        });

        return builder.AddJwtBearer(AuthenticationSchemes.VanSalesCustomer, options =>
        {
            options.TokenValidationParameters = Parameters(
                jwt, VanSalesCustomerTokenKey.Audience(jwt), VanSalesCustomerTokenKey.SigningKey(jwt));
            options.Events = new JwtBearerEvents { OnAuthenticationFailed = LogFailure };
        });
    }

    private static TokenValidationParameters Parameters(JwtSettings jwt, string audience, SecurityKey key) => new()
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = jwt.Issuer,
        ValidAudience = audience,
        IssuerSigningKey = key,
        ClockSkew = TimeSpan.FromMinutes(1) // Reduced clock skew for tighter security
    };

    private static Task LogFailure(AuthenticationFailedContext context)
    {
        var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger(typeof(ApiJwtBearer));

        if (context.Exception is SecurityTokenExpiredException expiredException)
        {
            logger.LogDebug(
                "Expired JWT rejected for {Path}. Expired at {ExpiresUtc:O}.",
                SensitiveDataSanitizer.SanitizeIdentifierForLog(context.Request.Path.Value),
                expiredException.Expires);
            return Task.CompletedTask;
        }

        // The message can quote the token's own header, which the caller wrote.
        logger.LogWarning("JWT authentication failed: {Error}", context.Exception.Message.ReplaceLineEndings(" "));
        return Task.CompletedTask;
    }
}
