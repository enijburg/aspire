using System.Security.Cryptography;
using System.Text;
using Aspire.GatewaySimulators;

namespace Aspire.ApplicationGatewaySimulator.Features.SessionAffinity;

// Opaque, process-local tokens scoped to one pool/settings/member combination.
// They influence destination choice only; they never confer authorization.
internal sealed class AffinityCookies(string pool, string settings, string cookieName, byte[] key)
{
    internal static bool ValidName(string name) => SyntheticKey.IsHeaderName(name) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && name.Length <= 100;

    internal string Token(string member) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{pool}\0{settings}\0{member}")));

    internal string? Read(HttpRequest request) =>
        request.IsHttps && request.Cookies.TryGetValue(cookieName + "CORS", out var cors) ? cors :
            request.Cookies.TryGetValue(cookieName, out var normal) ? normal : null;

    internal void Write(HttpContext context, string token)
    {
        // Register after selection: backend response headers are copied before this callback.
        context.Response.OnStarting(() =>
        {
            // Custom error pages and failed proxy requests must not pin clients to a failed member.
            if (context.Response.StatusCode >= 500) return Task.CompletedTask;
            // Do not allow backend-supplied cookies to impersonate gateway-managed affinity cookies.
            var headers = context.Response.Headers;
            if (headers.TryGetValue("Set-Cookie", out var values))
                headers["Set-Cookie"] = new Microsoft.Extensions.Primitives.StringValues(values.Where(value =>
                    value is not null && !value.StartsWith(cookieName + "=", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith(cookieName + "CORS=", StringComparison.OrdinalIgnoreCase)).ToArray());
            context.Response.Cookies.Append(cookieName, token, new CookieOptions
            {
                Path = "/", HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Lax, IsEssential = true
            });
            if (context.Request.IsHttps)
                context.Response.Cookies.Append(cookieName + "CORS", token, new CookieOptions
                {
                    Path = "/", HttpOnly = true, Secure = true, SameSite = SameSiteMode.None, IsEssential = true
                });
            return Task.CompletedTask;
        });
    }
}
