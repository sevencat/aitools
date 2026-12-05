using System.Security.Cryptography;
using System.Text;

namespace CbRemote.Server;

/// <summary>
/// 所有 /api 请求（除了健康检查）都必须携带令牌。
/// 令牌可以放在 X-CB-Token、Authorization: Bearer 或 ?token= 中（SSE 用查询串）。
/// </summary>
public static class TokenAuthExtensions
{
    public static IApplicationBuilder UseApiToken(this IApplicationBuilder app, RemoteOptions options)
    {
        return app.UseWhen(
            context => context.Request.Path.StartsWithSegments("/api") &&
                       !context.Request.Path.Equals("/api/health", StringComparison.OrdinalIgnoreCase),
            branch => branch.Use(async (context, next) =>
            {
                var provided = context.Request.Headers["X-CB-Token"].ToString();

                if (string.IsNullOrEmpty(provided))
                {
                    var authorization = context.Request.Headers.Authorization.ToString();
                    if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                    {
                        provided = authorization[7..].Trim();
                    }
                }

                if (string.IsNullOrEmpty(provided))
                {
                    provided = context.Request.Query["token"].ToString();
                }

                if (!TokenEquals(provided, options.ResolvedToken))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.ContentType = "application/json; charset=utf-8";
                    await context.Response.WriteAsync("{\"error\":\"invalid or missing token\"}");
                    return;
                }

                await next();
            }));
    }

    private static bool TokenEquals(string provided, string expected)
    {
        if (string.IsNullOrEmpty(provided) || string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(expected);

        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(a, b);
    }
}
