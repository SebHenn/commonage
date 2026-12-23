using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Commonage.Web.Forms;
using Commonage.Web.Identity;
using Commonage.Web.Search;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

namespace Commonage.Web.Contributions;

/// <summary>
/// Measures how long a form was open. The form carries the time it was shown, encrypted so it cannot be forged.
/// Programs that submit forms usually do so within a second; people need longer to fill in a title and consent.
/// </summary>
public class FormTimer(IDataProtectionProvider dataProtection, IOptions<ContributionOptions> options)
{
    private readonly IDataProtector _protector = dataProtection.CreateProtector("Commonage.Contributions.FormTimer");

    public string Start() =>
        _protector.Protect(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));

    public bool WasFilledInByAPerson(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return false;
        try
        {
            var shownAt = DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(_protector.Unprotect(token), CultureInfo.InvariantCulture));
            return DateTimeOffset.UtcNow - shownAt >= TimeSpan.FromSeconds(options.Value.MinimumFillSeconds);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }
}

public static class SpamProtection
{
    /// <summary>/contribute/{token}/thanks and /contribute/{token}/thanks/{reference}, and nothing else.</summary>
    private static bool IsThanksPage(PathString path)
    {
        var segments = path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length is 3 or 4
            && segments[0].Equals("contribute", StringComparison.OrdinalIgnoreCase)
            && segments[2].Equals("thanks", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Limits how often one IP address can send in contributions and try to log in. Only those POSTs count.</summary>
    /// <summary>
    /// Who a limit counts: the address, and for IPv6 the /64 it belongs to, because an ordinary connection holds a whole /64 and
    /// could otherwise use a new address for every try. An IPv4 address inside an IPv6 one counts as the IPv4 address.
    /// </summary>
    public static string ClientKey(IPAddress? address)
    {
        if (address is null)
            return "";
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    public static IServiceCollection AddRateLimits(this IServiceCollection services) =>
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
            {
                // Asked while someone types, so a group behind one address needs a lot of these. It only stops abuse.
                if (context.Request.Path.StartsWithSegments(DateCheck.Path))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "date check " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 3000, Window = TimeSpan.FromHours(1) });
                }

                // A reference in the address of the thanks page shows the title of what it belongs to, so guessing is slowed down.
                if ((HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method)) && IsThanksPage(context.Request.Path))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "thanks " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 200, Window = TimeSpan.FromHours(1) });
                }

                // Harvesters page through the archive; a varied query would get past any cache, so each address has its own budget.
                if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.StartsWithSegments(OaiPmh.Path))
                {
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "oai " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = 1200, Window = TimeSpan.FromHours(1) });
                }

                if (!HttpMethods.IsPost(context.Request.Method))
                    return RateLimitPartition.GetNoLimiter("not limited");

                // "Do you know more about this?" shares the contribution form's limit, but counts on its own.
                if (context.Request.Path.StartsWithSegments("/items") && context.Request.Path.Value!.TrimEnd('/').EndsWith("/tell", StringComparison.OrdinalIgnoreCase))
                {
                    var limit = context.RequestServices.GetRequiredService<IOptions<ContributionOptions>>().Value.MaxSubmissionsPerHour;
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "tell " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromHours(1) });
                }

                if (context.Request.Path.StartsWithSegments("/contribute"))
                {
                    var limit = context.RequestServices.GetRequiredService<IOptions<ContributionOptions>>().Value.MaxSubmissionsPerHour;
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "contribute " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromHours(1) });
                }

                // The second step of the login too: the code (or a recovery code) can be guessed as the password can.
                if (context.Request.Path.StartsWithSegments("/Account/Login") || (HttpMethods.IsPost(context.Request.Method) && context.Request.Path.StartsWithSegments("/Account/LoginTwoFactor")))
                {
                    var limit = context.RequestServices.GetRequiredService<IOptions<LoginOptions>>().Value.MaxAttemptsPerHour;
                    return RateLimitPartition.GetFixedWindowLimiter(
                        "login " + ClientKey(context.Connection.RemoteIpAddress),
                        _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromHours(1) });
                }

                return RateLimitPartition.GetNoLimiter("not limited");
            });
            options.OnRejected = async (rejected, cancellationToken) =>
            {
                // A refused login gets the normal error page, because the response stays empty.
                var path = rejected.HttpContext.Request.Path;
                var forContribution = path.StartsWithSegments("/contribute");
                if (!forContribution && !path.StartsWithSegments("/items"))
                    return;

                var localizer = rejected.HttpContext.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>();
                rejected.HttpContext.Response.ContentType = "text/plain; charset=utf-8";
                await rejected.HttpContext.Response.WriteAsync(forContribution
                    ? localizer["Many contributions were sent from your network in the last hour. Please try again later."]
                    : localizer["Many notes were sent from your network in the last hour. Please try again later."], cancellationToken);
            };
        });
}
