namespace ForgeMission.Runner.Settlement;

/// <summary>
/// The member a <c>/v1</c> door call is billed to. ForgeAPI sets <see cref="Name"/> after it has
/// authenticated the platform key and strips any client-supplied copy first; the runner has
/// internal ingress only, so ForgeAPI is the only way a request carrying it arrives.
/// </summary>
internal static class MemberIdHeader
{
    public const string Name = "X-Forge-Member-Id";

    /// <summary>Reject a <c>/v1</c> request whose member header is present but not a GUID, before
    /// any provider call is made.</summary>
    public static void UseValidation(WebApplication app) => app.Use(async (ctx, next) =>
    {
        if (ctx.Request.Path.StartsWithSegments("/v1") && IsMalformed(ctx.Request))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync($"Malformed {Name} header.", ctx.RequestAborted);
            return;
        }
        await next(ctx);
    });

    /// <summary>The member of the current request, or null when the header is absent.</summary>
    public static Guid? Read(HttpContext? ctx) =>
        ctx is not null && Guid.TryParse(ctx.Request.Headers[Name].ToString(), out var member) ? member : null;

    private static bool IsMalformed(HttpRequest request) =>
        request.Headers.TryGetValue(Name, out var value) && !Guid.TryParse(value.ToString(), out _);
}
